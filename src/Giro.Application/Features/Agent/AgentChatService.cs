using System.Text.Json;
using Giro.Application.Common.Interfaces;
using Giro.Application.Common.Models;
using Giro.Application.Features.Sales;
using Giro.Domain.Entities;
using Giro.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Giro.Application.Features.Agent;

public sealed class AgentChatService(
    IGiroDbContext db,
    IAIAgentClient aiClient,
    SalesWorkflowService salesWorkflow,
    ILogger<AgentChatService> logger)
{
    private const int MaxToolIterations = 6;

    public async Task<Result<AgentChatResponse>> ChatAsync(
        string enterpriseSlug,
        AgentChatRequest request,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Message))
            return Result<AgentChatResponse>.Failure("Message cannot be empty.");

        var normalizedSlug = enterpriseSlug.Trim().ToLowerInvariant();
        var enterprise = await db.Enterprises
            .Include(e => e.AgentConfiguration)
            .Include(e => e.PaymentConfigs)
            .FirstOrDefaultAsync(e => e.Slug == normalizedSlug && e.IsActive, ct);

        if (enterprise is null)
            return Result<AgentChatResponse>.Failure($"Enterprise '{enterpriseSlug}' not found.");

        var config = enterprise.AgentConfiguration ?? new AgentConfiguration(
            enterprise.Id,
            $"{enterprise.Name} Assistant",
            "Friendly sales and booking assistant.",
            $"Help customers buy or schedule offerings from {enterprise.Name}.");

        Conversation? conversation = null;
        if (request.ConversationId.HasValue)
        {
            conversation = await db.Conversations
                .Include(c => c.Messages.OrderBy(m => m.CreatedAtUtc))
                .FirstOrDefaultAsync(c => c.Id == request.ConversationId.Value && c.EnterpriseId == enterprise.Id, ct);
        }

        if (conversation is null)
        {
            conversation = new Conversation(enterprise.Id, request.CustomerName, request.CustomerEmail, request.ExternalChannelId);
            db.Conversations.Add(conversation);
        }
        else
        {
            conversation.UpdateCustomer(request.CustomerName, request.CustomerEmail);
        }

        db.ConversationMessages.Add(conversation.AddMessage("user", request.Message.Trim()));
        await db.SaveChangesAsync(ct);

        // Build conversation history for Gemini multi-turn context.
        var turns = new List<AgentTurn>();
        foreach (var msg in conversation.Messages.OrderBy(m => m.CreatedAtUtc))
        {
            if (msg.Role is "user" or "model")
                turns.Add(new AgentTurn(msg.Role, Text: msg.Content));
        }

        var enabledProviders = enterprise.PaymentConfigs
            .Where(p => p.IsEnabled)
            .Select(p => p.Provider.ToString())
            .ToList();

        var systemPrompt = BuildSystemPrompt(enterprise, config, conversation, enabledProviders);

        Guid? createdOrderId = null;
        string? checkoutUrl = null;
        string? paymentProvider = null;
        var toolsExecuted = new List<string>();
        string finalReply = "I'm sorry, I couldn't complete that request right now. Please try again.";

        for (var iteration = 0; iteration < MaxToolIterations; iteration++)
        {
            var aiResponse = await aiClient.GenerateAsync(
                new AgentModelRequest(
                    config.ModelName,
                    systemPrompt,
                    config.Temperature,
                    turns,
                    AgentToolDefinitions.All),
                ct);

            if (aiResponse.FunctionCalls.Count == 0)
            {
                finalReply = string.IsNullOrWhiteSpace(aiResponse.Text)
                    ? finalReply
                    : aiResponse.Text.Trim();
                break;
            }

            foreach (var call in aiResponse.FunctionCalls)
            {
                toolsExecuted.Add(call.Name);
                turns.Add(new AgentTurn("model", FunctionCall: call));

                var toolResult = await ExecuteToolAsync(enterprise, conversation, call, ct);

                if (call.Name == "create_order_and_payment_link"
                    && toolResult.TryGetProperty("order_id", out var orderIdEl)
                    && Guid.TryParse(orderIdEl.GetString(), out var parsedOrderId))
                {
                    createdOrderId = parsedOrderId;
                    checkoutUrl = toolResult.TryGetProperty("checkout_url", out var urlEl) ? urlEl.GetString() : null;
                    paymentProvider = toolResult.TryGetProperty("payment_provider", out var provEl) ? provEl.GetString() : null;
                }

                db.ConversationMessages.Add(conversation.AddMessage("tool", toolResult.GetRawText(), call.Name));
                turns.Add(new AgentTurn(
                    "function",
                    FunctionResponseName: call.Name,
                    FunctionResponsePayload: toolResult));
            }
        }

        db.ConversationMessages.Add(conversation.AddMessage("model", finalReply));
        await db.SaveChangesAsync(ct);

        return Result<AgentChatResponse>.Success(new AgentChatResponse(
            conversation.Id,
            finalReply,
            createdOrderId,
            checkoutUrl,
            paymentProvider,
            toolsExecuted));
    }

    private async Task<JsonElement> ExecuteToolAsync(
        Enterprise enterprise,
        Conversation conversation,
        AgentFunctionCall call,
        CancellationToken ct)
    {
        try
        {
            return call.Name switch
            {
                "list_offerings" => await HandleListOfferingsAsync(enterprise.Id, call.Arguments, ct),
                "get_offering_details" => await HandleGetOfferingDetailsAsync(enterprise.Id, call.Arguments, ct),
                "check_availability" => await HandleCheckAvailabilityAsync(enterprise.Id, call.Arguments, ct),
                "create_order_and_payment_link" => await HandleCreateOrderAsync(enterprise, conversation, call.Arguments, ct),
                "get_order_status" => await HandleGetOrderStatusAsync(enterprise.Id, call.Arguments, ct),
                _ => ToJson(new { error = $"Unknown tool '{call.Name}'." })
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Tool {ToolName} failed for enterprise {EnterpriseSlug}", call.Name, enterprise.Slug);
            return ToJson(new { error = ex.Message });
        }
    }

    private async Task<JsonElement> HandleListOfferingsAsync(Guid enterpriseId, JsonElement args, CancellationToken ct)
    {
        var query = db.Offerings.Where(o => o.EnterpriseId == enterpriseId && o.IsActive);
        var typeStr = GetString(args, "type");
        if (!string.IsNullOrWhiteSpace(typeStr) && Enum.TryParse<OfferingType>(typeStr, true, out var parsedType))
            query = query.Where(o => o.Type == parsedType);

        var items = await query.OrderBy(o => o.Name)
            .Select(o => new
            {
                offering_id = o.Id,
                type = o.Type.ToString(),
                sku = o.Sku,
                name = o.Name,
                description = o.Description,
                base_price = o.BasePrice,
                currency = o.Currency,
                requires_scheduling = o.RequiresScheduling,
                stock_quantity = o.StockQuantity
            })
            .ToListAsync(ct);

        return ToJson(new { count = items.Count, offerings = items });
    }

    private async Task<JsonElement> HandleGetOfferingDetailsAsync(Guid enterpriseId, JsonElement args, CancellationToken ct)
    {
        if (!TryGetGuid(args, "offering_id", out var offeringId))
            return ToJson(new { error = "Valid offering_id GUID is required." });

        var offering = await db.Offerings
            .FirstOrDefaultAsync(o => o.Id == offeringId && o.EnterpriseId == enterpriseId && o.IsActive, ct);

        if (offering is null)
            return ToJson(new { error = "Offering not found." });

        using var attrsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(offering.CustomAttributesJson) ? "{}" : offering.CustomAttributesJson);
        return ToJson(new
        {
            offering_id = offering.Id,
            type = offering.Type.ToString(),
            sku = offering.Sku,
            name = offering.Name,
            description = offering.Description,
            base_price = offering.BasePrice,
            currency = offering.Currency,
            requires_scheduling = offering.RequiresScheduling,
            stock_quantity = offering.StockQuantity,
            custom_attributes = attrsDoc.RootElement.Clone()
        });
    }

    private async Task<JsonElement> HandleCheckAvailabilityAsync(Guid enterpriseId, JsonElement args, CancellationToken ct)
    {
        if (!TryGetGuid(args, "offering_id", out var offeringId))
            return ToJson(new { error = "Valid offering_id GUID is required." });

        var query = db.ScheduleSlots
            .Where(s => s.EnterpriseId == enterpriseId && s.OfferingId == offeringId && s.IsActive && s.ReservedCount < s.Capacity);

        if (DateTimeOffset.TryParse(GetString(args, "from_utc"), out var from))
            query = query.Where(s => s.EndAtUtc >= from.ToUniversalTime());
        if (DateTimeOffset.TryParse(GetString(args, "to_utc"), out var to))
            query = query.Where(s => s.StartAtUtc <= to.ToUniversalTime());

        var slots = await query.OrderBy(s => s.StartAtUtc).Take(25).ToListAsync(ct);

        return ToJson(new
        {
            available_slots = slots.Select(s => new
            {
                schedule_slot_id = s.Id,
                label = s.Label,
                start_at_utc = s.StartAtUtc,
                end_at_utc = s.EndAtUtc,
                available_capacity = s.AvailableCapacity,
                price_override = s.PriceOverride
            })
        });
    }

    private async Task<JsonElement> HandleCreateOrderAsync(
        Enterprise enterprise,
        Conversation conversation,
        JsonElement args,
        CancellationToken ct)
    {
        if (!TryGetGuid(args, "offering_id", out var offeringId))
            return ToJson(new { error = "Valid offering_id GUID is required." });

        var quantity = GetInt(args, "quantity") ?? 1;
        var customerName = GetString(args, "customer_name") ?? conversation.CustomerName;
        var customerEmail = GetString(args, "customer_email") ?? conversation.CustomerEmail;

        if (string.IsNullOrWhiteSpace(customerName) || string.IsNullOrWhiteSpace(customerEmail))
            return ToJson(new { error = "Customer name and email are required before creating an order." });

        Guid? slotId = TryGetGuid(args, "schedule_slot_id", out var parsedSlot) ? parsedSlot : null;
        DateTimeOffset? customStart = DateTimeOffset.TryParse(GetString(args, "custom_start_utc"), out var s) ? s : null;
        DateTimeOffset? customEnd = DateTimeOffset.TryParse(GetString(args, "custom_end_utc"), out var e) ? e : null;

        PaymentProviderType? preferredProvider = null;
        var providerStr = GetString(args, "payment_provider");
        if (!string.IsNullOrWhiteSpace(providerStr) && Enum.TryParse<PaymentProviderType>(providerStr, true, out var pp))
            preferredProvider = pp;

        conversation.UpdateCustomer(customerName, customerEmail);

        var result = await salesWorkflow.CreateSaleAndCheckoutAsync(
            new CreateSaleAndCheckoutRequest(
                enterprise.Id,
                conversation.Id,
                offeringId,
                quantity,
                customerName,
                customerEmail,
                GetString(args, "customer_phone"),
                slotId,
                customStart,
                customEnd,
                preferredProvider,
                GetString(args, "selected_options_json"),
                GetString(args, "notes")),
            ct);

        if (result.IsFailure)
            return ToJson(new { error = result.Error });

        var dto = result.Value!;
        return ToJson(new
        {
            order_id = dto.OrderId.ToString(),
            status = dto.Status.ToString(),
            total_amount = dto.TotalAmount,
            currency = dto.Currency,
            payment_provider = dto.PaymentProvider.ToString(),
            checkout_url = dto.CheckoutUrl,
            booking_id = dto.BookingId?.ToString(),
            scheduled_start_utc = dto.ScheduledStartAtUtc,
            scheduled_end_utc = dto.ScheduledEndAtUtc
        });
    }

    private async Task<JsonElement> HandleGetOrderStatusAsync(Guid enterpriseId, JsonElement args, CancellationToken ct)
    {
        if (!TryGetGuid(args, "order_id", out var orderId))
            return ToJson(new { error = "Valid order_id GUID is required." });

        var order = await db.SaleOrders
            .Include(o => o.Bookings)
            .FirstOrDefaultAsync(o => o.Id == orderId && o.EnterpriseId == enterpriseId, ct);

        if (order is null)
            return ToJson(new { error = "Order not found." });

        return ToJson(new
        {
            order_id = order.Id,
            status = order.Status.ToString(),
            total_amount = order.TotalAmount,
            currency = order.Currency,
            payment_provider = order.PaymentProvider.ToString(),
            checkout_url = order.CheckoutUrl,
            paid_at_utc = order.PaidAtUtc,
            bookings = order.Bookings.Select(b => new
            {
                booking_id = b.Id,
                status = b.Status.ToString(),
                start_at_utc = b.StartAtUtc,
                end_at_utc = b.EndAtUtc
            })
        });
    }

    private static string BuildSystemPrompt(
        Enterprise enterprise,
        AgentConfiguration config,
        Conversation conversation,
        IReadOnlyList<string> enabledProviders)
    {
        var providersText = enabledProviders.Count > 0
            ? string.Join(", ", enabledProviders)
            : "None configured yet (let the customer know checkout is temporarily unavailable)";

        return $"""
            You are {config.AgentName}, the AI sales and booking agent for {enterprise.Name}.
            Current UTC time: {DateTimeOffset.UtcNow:O}
            Enterprise timezone: {enterprise.Timezone}
            Default currency: {enterprise.DefaultCurrency}
            Preferred language: {config.Language}
            Enabled payment providers: {providersText}

            Persona: {config.Persona}
            Enterprise instructions: {config.SystemInstructions}
            Booking policy: {config.BookingPolicy ?? "Standard confirmation upon payment approval."}

            Known customer context:
            - Name: {conversation.CustomerName ?? "(unknown)"}
            - Email: {conversation.CustomerEmail ?? "(unknown)"}

            Rules:
            1. Always call `list_offerings` / `get_offering_details` / `check_availability` before quoting prices, stock, or dates. Never invent prices or availability.
            2. Before calling `create_order_and_payment_link`, confirm the exact offering, quantity, schedule slot/dates (when required), customer name, and customer email.
            3. After `create_order_and_payment_link` succeeds, clearly present the order summary, total price, scheduled date/time (if any), and the payment checkout link so the customer can pay immediately.
            4. Your goal is to handle the entire sale and scheduling end-to-end so the enterprise only needs to receive the payment.
            """;
    }

    private static JsonElement ToJson(object obj) => JsonSerializer.SerializeToElement(obj);

    private static string? GetString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;

    private static int? GetInt(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var val))
            return null;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var i))
            return i;
        return val.ValueKind == JsonValueKind.String && int.TryParse(val.GetString(), out var parsed) ? parsed : null;
    }

    private static bool TryGetGuid(JsonElement obj, string name, out Guid guid)
    {
        guid = Guid.Empty;
        var str = GetString(obj, name);
        return !string.IsNullOrWhiteSpace(str) && Guid.TryParse(str, out guid);
    }
}
