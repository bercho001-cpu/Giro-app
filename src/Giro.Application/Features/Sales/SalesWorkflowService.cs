using Giro.Application.Common.Interfaces;
using Giro.Application.Common.Models;
using Giro.Domain.Entities;
using Giro.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Giro.Application.Features.Sales;

public sealed record CreateSaleAndCheckoutRequest(
    Guid EnterpriseId,
    Guid? ConversationId,
    Guid OfferingId,
    int Quantity,
    string CustomerName,
    string CustomerEmail,
    string? CustomerPhone = null,
    Guid? ScheduleSlotId = null,
    DateTimeOffset? CustomStartAtUtc = null,
    DateTimeOffset? CustomEndAtUtc = null,
    PaymentProviderType? PreferredProvider = null,
    string? SelectedOptionsJson = null,
    string? Notes = null);

public sealed record SaleOrderResultDto(
    Guid OrderId,
    OrderStatus Status,
    decimal TotalAmount,
    string Currency,
    PaymentProviderType PaymentProvider,
    string CheckoutUrl,
    Guid? BookingId,
    DateTimeOffset? ScheduledStartAtUtc,
    DateTimeOffset? ScheduledEndAtUtc);

public sealed class SalesWorkflowService(
    IGiroDbContext db,
    IPaymentGatewayResolver paymentGatewayResolver,
    ISecretProtector secretProtector,
    IPublicUrlProvider publicUrlProvider,
    ILogger<SalesWorkflowService> logger)
{
    public async Task<Result<SaleOrderResultDto>> CreateSaleAndCheckoutAsync(
        CreateSaleAndCheckoutRequest request,
        CancellationToken ct)
    {
        if (request.Quantity <= 0)
            return Result<SaleOrderResultDto>.Failure("Quantity must be at least 1.");

        var enterprise = await db.Enterprises
            .Include(e => e.AgentConfiguration)
            .Include(e => e.PaymentConfigs)
            .FirstOrDefaultAsync(e => e.Id == request.EnterpriseId && e.IsActive, ct);

        if (enterprise is null)
            return Result<SaleOrderResultDto>.Failure("Enterprise not found or inactive.");

        var offering = await db.Offerings
            .FirstOrDefaultAsync(o => o.Id == request.OfferingId && o.EnterpriseId == enterprise.Id && o.IsActive, ct);

        if (offering is null)
            return Result<SaleOrderResultDto>.Failure("Offering not found or inactive.");

        if (!offering.HasSufficientStock(request.Quantity))
            return Result<SaleOrderResultDto>.Failure($"Insufficient stock for '{offering.Name}'. Available: {offering.StockQuantity}.");

        ScheduleSlot? slot = null;
        DateTimeOffset? bookingStart = null;
        DateTimeOffset? bookingEnd = null;
        decimal unitPrice = offering.BasePrice;

        if (request.ScheduleSlotId.HasValue)
        {
            slot = await db.ScheduleSlots
                .FirstOrDefaultAsync(s => s.Id == request.ScheduleSlotId.Value && s.OfferingId == offering.Id && s.EnterpriseId == enterprise.Id, ct);

            if (slot is null)
                return Result<SaleOrderResultDto>.Failure("Selected schedule slot was not found.");

            if (!slot.CanReserve(request.Quantity))
                return Result<SaleOrderResultDto>.Failure($"Selected slot has only {slot.AvailableCapacity} spot(s) left.");

            bookingStart = slot.StartAtUtc;
            bookingEnd = slot.EndAtUtc;
            if (slot.PriceOverride.HasValue)
                unitPrice = slot.PriceOverride.Value;
        }
        else if (offering.RequiresScheduling)
        {
            if (!request.CustomStartAtUtc.HasValue || !request.CustomEndAtUtc.HasValue)
                return Result<SaleOrderResultDto>.Failure($"'{offering.Name}' requires a schedule slot or start/end dates to book.");
            if (request.CustomEndAtUtc.Value <= request.CustomStartAtUtc.Value)
                return Result<SaleOrderResultDto>.Failure("Booking end time must be after start time.");

            bookingStart = request.CustomStartAtUtc.Value.ToUniversalTime();
            bookingEnd = request.CustomEndAtUtc.Value.ToUniversalTime();
        }

        // Resolve payment provider: preferred -> enterprise default -> any enabled provider.
        var providerType = request.PreferredProvider ?? enterprise.DefaultPaymentProvider;
        var paymentConfig = enterprise.PaymentConfigs.FirstOrDefault(p => p.Provider == providerType && p.IsEnabled)
            ?? enterprise.PaymentConfigs.FirstOrDefault(p => p.IsEnabled);

        if (paymentConfig is null)
            return Result<SaleOrderResultDto>.Failure("No payment provider (Stripe, MercadoPago, or PayPal) is enabled for this enterprise.");

        // 1. Reserve inventory & schedule slot tentatively, persist order + Outbox events.
        offering.ReserveStock(request.Quantity);
        slot?.Reserve(request.Quantity);

        var order = new SaleOrder(
            enterprise.Id,
            request.ConversationId,
            request.CustomerName,
            request.CustomerEmail,
            request.CustomerPhone,
            offering.Currency,
            paymentConfig.Provider,
            request.Notes);

        order.AddItem(offering.Id, offering.Name, request.Quantity, unitPrice, request.SelectedOptionsJson);
        order.SubmitForPayment();
        db.SaleOrders.Add(order);

        Booking? booking = null;
        if (bookingStart.HasValue && bookingEnd.HasValue)
        {
            booking = new Booking(
                enterprise.Id,
                order.Id,
                offering.Id,
                slot?.Id,
                request.CustomerName,
                request.CustomerEmail,
                bookingStart.Value,
                bookingEnd.Value,
                request.Quantity,
                request.SelectedOptionsJson);
            db.Bookings.Add(booking);
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result<SaleOrderResultDto>.Failure("That schedule slot was just booked by another customer. Please choose another slot.");
        }

        // 2. Generate checkout link on the selected provider (Stripe / MercadoPago / PayPal).
        var baseUrl = publicUrlProvider.BaseUrl.TrimEnd('/');
        var providerSlug = paymentConfig.Provider.ToString().ToLowerInvariant();
        var successUrl = enterprise.AgentConfiguration?.SuccessRedirectUrl
            ?? $"{baseUrl}/api/orders/{order.Id}?status=success";
        var cancelUrl = enterprise.AgentConfiguration?.CancelRedirectUrl
            ?? $"{baseUrl}/api/orders/{order.Id}?status=cancelled";
        var notificationUrl = $"{baseUrl}/api/webhooks/{enterprise.Slug}/{providerSlug}";

        var context = new PaymentGatewayContext(
            enterprise.Id,
            enterprise.Slug,
            paymentConfig.Provider,
            paymentConfig.UseSandbox,
            secretProtector.Unprotect(paymentConfig.ProtectedCredentialsJson),
            paymentConfig.ProtectedWebhookSecret is null ? null : secretProtector.Unprotect(paymentConfig.ProtectedWebhookSecret),
            paymentConfig.ExternalWebhookId);

        CreateCheckoutResult checkout;
        try
        {
            var gateway = paymentGatewayResolver.Resolve(paymentConfig.Provider);
            checkout = await gateway.CreateCheckoutAsync(
                context,
                new CreateCheckoutRequest(
                    order.Id,
                    order.CustomerName,
                    order.CustomerEmail,
                    order.Currency,
                    order.TotalAmount,
                    [new CreateCheckoutItem(offering.Name, offering.Description, request.Quantity, unitPrice)],
                    successUrl,
                    cancelUrl,
                    notificationUrl),
                ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to generate {Provider} checkout link for order {OrderId}", paymentConfig.Provider, order.Id);
            // Compensate hold immediately so inventory/slots don't stay locked.
            offering.ReleaseStock(request.Quantity);
            slot?.Release(request.Quantity);
            booking?.Cancel("Payment link creation failed.");
            order.Cancel();
            await db.SaveChangesAsync(ct);
            return Result<SaleOrderResultDto>.Failure($"Payment provider ({paymentConfig.Provider}) failed to create checkout link: {ex.Message}");
        }

        var transaction = new PaymentTransaction(
            enterprise.Id,
            order.Id,
            paymentConfig.Provider,
            order.TotalAmount,
            order.Currency,
            checkout.ExternalReferenceId,
            checkout.CheckoutUrl);

        order.AttachCheckoutUrl(checkout.CheckoutUrl);
        db.PaymentTransactions.Add(transaction);
        await db.SaveChangesAsync(ct);

        return Result<SaleOrderResultDto>.Success(new SaleOrderResultDto(
            order.Id,
            order.Status,
            order.TotalAmount,
            order.Currency,
            paymentConfig.Provider,
            checkout.CheckoutUrl,
            booking?.Id,
            booking?.StartAtUtc,
            booking?.EndAtUtc));
    }
}
