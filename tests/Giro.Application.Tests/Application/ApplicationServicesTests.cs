using System.Text.Json;
using Giro.Application.Common.Models;
using Giro.Application.EventHandlers;
using Giro.Application.Features.Agent;
using Giro.Application.Features.Enterprises;
using Giro.Application.Features.Offerings;
using Giro.Application.Features.Sales;
using Giro.Application.Tests.TestSupport;
using Giro.Domain.Entities;
using Giro.Domain.Enums;
using Giro.Domain.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Giro.Application.Tests.Application;

/// <summary>
/// Application layer tests aligned with Implementing Domain-Driven Design (Vaughn Vernon, 2013):
/// verifies Application Services orchestration, multi-tenant Bounded Context isolation,
/// compensating transactions, webhook validation flow, AI tool loop, and Event Handlers.
/// </summary>
public sealed class ApplicationServicesTests
{
    // ── EnterpriseService ──────────────────────────────────────────────────

    [Fact]
    public async Task EnterpriseService_CreateGetListAndDuplicateSlugGuard()
    {
        await using var db = InMemoryGiroDbContext.Create();
        var service = new EnterpriseService(db, new PrefixSecretProtector());

        var created = await service.CreateAsync(new CreateEnterpriseRequest(
            "Vista Travels", "  VISTA  ", "brl", "America/Sao_Paulo",
            PaymentProviderType.MercadoPago, "https://vista.example/hook", "my-secret"), CancellationToken.None);

        Assert.True(created.IsSuccess);
        Assert.Equal("vista", created.Value!.Slug);
        Assert.NotNull(created.Value.Agent);

        var stored = await db.Enterprises.SingleAsync();
        Assert.Equal("ENC::my-secret", stored.WebhookSigningSecretProtected);

        var duplicate = await service.CreateAsync(new CreateEnterpriseRequest("Vista 2", "vista"), CancellationToken.None);
        Assert.True(duplicate.IsFailure);

        var fetched = await service.GetBySlugAsync("  VISTA ", CancellationToken.None);
        Assert.True(fetched.IsSuccess);
        Assert.Equal(created.Value.Id, fetched.Value!.Id);

        var missing = await service.GetBySlugAsync("does-not-exist", CancellationToken.None);
        Assert.True(missing.IsFailure);

        var list = await service.ListAsync(CancellationToken.None);
        Assert.Single(list.Value!);
    }

    [Fact]
    public async Task EnterpriseService_ConfigureAgentAndPaymentProviders_ValidateAndEncryptSecrets()
    {
        await using var db = InMemoryGiroDbContext.Create();
        var service = new EnterpriseService(db, new PrefixSecretProtector());
        await service.CreateAsync(new CreateEnterpriseRequest("Sol Hotel", "sol-hotel"), CancellationToken.None);

        var missingEnt = await service.ConfigureAgentAsync("unknown", new ConfigureAgentRequest("A", "P", "S"), CancellationToken.None);
        Assert.True(missingEnt.IsFailure);

        var agentRes = await service.ConfigureAgentAsync("sol-hotel", new ConfigureAgentRequest(
            "Sol", "Warm concierge", "Book rooms", "gemini-2.5-flash", 0.3, "pt-BR"), CancellationToken.None);
        Assert.True(agentRes.IsSuccess);
        Assert.Equal("Sol", agentRes.Value!.AgentName);

        // Missing required keys per provider.
        Assert.True((await service.ConfigurePaymentProviderAsync("sol-hotel",
            new ConfigurePaymentProviderRequest(PaymentProviderType.Stripe, true, true, ParseJson("\"not-an-object\"")), CancellationToken.None)).IsFailure);
        Assert.True((await service.ConfigurePaymentProviderAsync("sol-hotel",
            new ConfigurePaymentProviderRequest(PaymentProviderType.Stripe, true, true, ParseJson("{}")), CancellationToken.None)).IsFailure);
        Assert.True((await service.ConfigurePaymentProviderAsync("sol-hotel",
            new ConfigurePaymentProviderRequest(PaymentProviderType.MercadoPago, true, true, ParseJson("{}")), CancellationToken.None)).IsFailure);
        Assert.True((await service.ConfigurePaymentProviderAsync("sol-hotel",
            new ConfigurePaymentProviderRequest(PaymentProviderType.PayPal, true, true, ParseJson("{\"clientId\":\"id\"}")), CancellationToken.None)).IsFailure);

        // Valid Stripe config encrypts credentials and webhook secret.
        var stripeOk = await service.ConfigurePaymentProviderAsync("sol-hotel",
            new ConfigurePaymentProviderRequest(PaymentProviderType.Stripe, true, true,
                ParseJson("{\"secretKey\":\"sk_test_123\"}"), WebhookSecret: "whsec_abc"), CancellationToken.None);
        Assert.True(stripeOk.IsSuccess);
        Assert.True(stripeOk.Value!.HasCredentials);
        Assert.True(stripeOk.Value.HasWebhookSecret);

        var savedConfig = await db.EnterprisePaymentConfigs.SingleAsync();
        Assert.StartsWith(PrefixSecretProtector.Prefix, savedConfig.ProtectedCredentialsJson);
        Assert.StartsWith(PrefixSecretProtector.Prefix, savedConfig.ProtectedWebhookSecret!);

        // Updating without WebhookSecret preserves existing encrypted webhook secret.
        var updated = await service.ConfigurePaymentProviderAsync("sol-hotel",
            new ConfigurePaymentProviderRequest(PaymentProviderType.Stripe, false, false,
                ParseJson("{\"secretKey\":\"sk_live_999\"}"), WebhookSecret: null), CancellationToken.None);
        Assert.True(updated.IsSuccess);
        Assert.False(updated.Value!.IsEnabled);
        Assert.True(updated.Value.HasWebhookSecret);
    }

    // ── OfferingService & Tenant Isolation ─────────────────────────────────

    [Fact]
    public async Task OfferingService_EnforcesTenantIsolationAndFiltersCorrectly()
    {
        await using var db = InMemoryGiroDbContext.Create();
        var entService = new EnterpriseService(db, new PrefixSecretProtector());
        await entService.CreateAsync(new CreateEnterpriseRequest("Alpha", "alpha", "BRL"), CancellationToken.None);
        await entService.CreateAsync(new CreateEnterpriseRequest("Beta", "beta", "USD"), CancellationToken.None);

        var offService = new OfferingService(db);

        var alphaTrip = await offService.CreateAsync("alpha", new CreateOfferingRequest(
            OfferingType.Trip, "T1", "Alpha Trip", "Tour", 100m, Currency: null, RequiresScheduling: true), CancellationToken.None);
        Assert.True(alphaTrip.IsSuccess);
        Assert.Equal("BRL", alphaTrip.Value!.Currency); // inherited enterprise default

        var betaHotel = await offService.CreateAsync("beta", new CreateOfferingRequest(
            OfferingType.Hotel, "H1", "Beta Hotel", "Suite", 300m, "USD", RequiresScheduling: true), CancellationToken.None);
        Assert.True(betaHotel.IsSuccess);

        // Tenant B cannot update Tenant A's offering.
        var crossTenantUpdate = await offService.UpdateAsync("beta", alphaTrip.Value.Id, new UpdateOfferingRequest(
            OfferingType.Trip, "Hacked", "Desc", 1m, "USD", true, null, null, null, true), CancellationToken.None);
        Assert.True(crossTenantUpdate.IsFailure);

        // Deactivate and test filters.
        var deactivated = await offService.UpdateAsync("alpha", alphaTrip.Value.Id, new UpdateOfferingRequest(
            OfferingType.Trip, "Alpha Trip", "Tour", 100m, "BRL", true, 5, null, null, IsActive: false), CancellationToken.None);
        Assert.True(deactivated.IsSuccess);

        var activeOnly = await offService.ListAsync("alpha", null, onlyActive: true, CancellationToken.None);
        Assert.Empty(activeOnly.Value!);
        var includeInactive = await offService.ListAsync("alpha", OfferingType.Trip, onlyActive: false, CancellationToken.None);
        Assert.Single(includeInactive.Value!);

        // Schedule slots enforce tenant ownership and UTC window filtering.
        Assert.True((await offService.CreateSlotAsync("beta", alphaTrip.Value.Id,
            new CreateScheduleSlotRequest(DateTimeOffset.UtcNow.AddDays(1), DateTimeOffset.UtcNow.AddDays(2), 4), CancellationToken.None)).IsFailure);

        var slot1 = await offService.CreateSlotAsync("alpha", alphaTrip.Value.Id,
            new CreateScheduleSlotRequest(DateTimeOffset.UtcNow.AddDays(1), DateTimeOffset.UtcNow.AddDays(2), 4), CancellationToken.None);
        var slot2 = await offService.CreateSlotAsync("alpha", alphaTrip.Value.Id,
            new CreateScheduleSlotRequest(DateTimeOffset.UtcNow.AddDays(20), DateTimeOffset.UtcNow.AddDays(21), 4), CancellationToken.None);
        Assert.True(slot1.IsSuccess && slot2.IsSuccess);

        var filtered = await offService.ListSlotsAsync("alpha", alphaTrip.Value.Id,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(5), CancellationToken.None);
        Assert.Single(filtered.Value!);
        Assert.Equal(slot1.Value!.Id, filtered.Value![0].Id);
    }

    // ── SalesWorkflowService ───────────────────────────────────────────────

    [Fact]
    public async Task SalesWorkflowService_ValidatesGuardsAndFallsBackToEnabledProvider()
    {
        await using var db = InMemoryGiroDbContext.Create();
        var enterprise = new Enterprise("Peak", "peak", "USD", "UTC", PaymentProviderType.Stripe);
        var offering = new Offering(enterprise.Id, OfferingType.Trip, "TR-1", "Hike", "Guided hike", 100m, "USD", requiresScheduling: true, stockQuantity: 2);
        var slot = new ScheduleSlot(enterprise.Id, offering.Id, DateTimeOffset.UtcNow.AddDays(5), DateTimeOffset.UtcNow.AddDays(6), capacity: 1);

        db.Enterprises.Add(enterprise);
        db.Offerings.Add(offering);
        db.ScheduleSlots.Add(slot);
        await db.SaveChangesAsync();

        var service = new SalesWorkflowService(
            db, new StubPaymentGatewayResolver(new StubPaymentGateway(PaymentProviderType.MercadoPago)),
            new PrefixSecretProtector(), new FixedPublicUrlProvider(), NullLogger<SalesWorkflowService>.Instance);

        Assert.True((await service.CreateSaleAndCheckoutAsync(new CreateSaleAndCheckoutRequest(
            enterprise.Id, null, offering.Id, 0, "Ana", "ana@example.com"), CancellationToken.None)).IsFailure);
        Assert.True((await service.CreateSaleAndCheckoutAsync(new CreateSaleAndCheckoutRequest(
            Guid.NewGuid(), null, offering.Id, 1, "Ana", "ana@example.com"), CancellationToken.None)).IsFailure);
        Assert.True((await service.CreateSaleAndCheckoutAsync(new CreateSaleAndCheckoutRequest(
            enterprise.Id, null, Guid.NewGuid(), 1, "Ana", "ana@example.com"), CancellationToken.None)).IsFailure);
        Assert.True((await service.CreateSaleAndCheckoutAsync(new CreateSaleAndCheckoutRequest(
            enterprise.Id, null, offering.Id, 3, "Ana", "ana@example.com"), CancellationToken.None)).IsFailure); // insufficient stock
        Assert.True((await service.CreateSaleAndCheckoutAsync(new CreateSaleAndCheckoutRequest(
            enterprise.Id, null, offering.Id, 2, "Ana", "ana@example.com", ScheduleSlotId: slot.Id), CancellationToken.None)).IsFailure); // slot cap 1
        Assert.True((await service.CreateSaleAndCheckoutAsync(new CreateSaleAndCheckoutRequest(
            enterprise.Id, null, offering.Id, 1, "Ana", "ana@example.com"), CancellationToken.None)).IsFailure); // missing slot/dates
        Assert.True((await service.CreateSaleAndCheckoutAsync(new CreateSaleAndCheckoutRequest(
            enterprise.Id, null, offering.Id, 1, "Ana", "ana@example.com",
            CustomStartAtUtc: DateTimeOffset.UtcNow.AddDays(3), CustomEndAtUtc: DateTimeOffset.UtcNow.AddDays(2)), CancellationToken.None)).IsFailure);
        Assert.True((await service.CreateSaleAndCheckoutAsync(new CreateSaleAndCheckoutRequest(
            enterprise.Id, null, offering.Id, 1, "Ana", "ana@example.com", ScheduleSlotId: slot.Id), CancellationToken.None)).IsFailure); // no enabled provider

        // Enable MercadoPago (not enterprise default Stripe) -> should fall back cleanly.
        db.EnterprisePaymentConfigs.Add(new EnterprisePaymentConfig(
            enterprise.Id, PaymentProviderType.MercadoPago, true, true, "ENC::{\"accessToken\":\"TEST-1\"}"));
        await db.SaveChangesAsync();

        var ok = await service.CreateSaleAndCheckoutAsync(new CreateSaleAndCheckoutRequest(
            enterprise.Id, null, offering.Id, 1, "Ana", "ana@example.com", ScheduleSlotId: slot.Id), CancellationToken.None);

        Assert.True(ok.IsSuccess);
        Assert.Equal(PaymentProviderType.MercadoPago, ok.Value!.PaymentProvider);
        Assert.Equal(100m, ok.Value.TotalAmount);
    }

    [Fact]
    public async Task SalesWorkflowService_CompensatesHoldWhenPaymentGatewayThrows()
    {
        await using var db = InMemoryGiroDbContext.Create();
        var enterprise = new Enterprise("Vista", "vista", "USD", "UTC", PaymentProviderType.Stripe);
        db.Enterprises.Add(enterprise);
        db.EnterprisePaymentConfigs.Add(new EnterprisePaymentConfig(
            enterprise.Id, PaymentProviderType.Stripe, true, true, "ENC::{\"secretKey\":\"sk_test\"}"));

        var offering = new Offering(enterprise.Id, OfferingType.Trip, "RIO", "Rio", "Tour", 200m, "USD", true, stockQuantity: 5);
        var slot = new ScheduleSlot(enterprise.Id, offering.Id, DateTimeOffset.UtcNow.AddDays(5), DateTimeOffset.UtcNow.AddDays(6), capacity: 5);
        db.Offerings.Add(offering);
        db.ScheduleSlots.Add(slot);
        await db.SaveChangesAsync();

        var failingGateway = new StubPaymentGateway(
            PaymentProviderType.Stripe,
            onCreateCheckout: _ => throw new InvalidOperationException("Stripe 503"));

        var service = new SalesWorkflowService(
            db, new StubPaymentGatewayResolver(failingGateway),
            new PrefixSecretProtector(), new FixedPublicUrlProvider(), NullLogger<SalesWorkflowService>.Instance);

        var result = await service.CreateSaleAndCheckoutAsync(new CreateSaleAndCheckoutRequest(
            enterprise.Id, null, offering.Id, 2, "Ana", "ana@example.com", ScheduleSlotId: slot.Id), CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Contains("Stripe 503", result.Error);
        Assert.Equal(5, (await db.Offerings.FirstAsync()).StockQuantity); // compensated!
        Assert.Equal(0, (await db.ScheduleSlots.FirstAsync()).ReservedCount); // compensated!
        Assert.Equal(OrderStatus.Cancelled, (await db.SaleOrders.FirstAsync()).Status);
        Assert.Equal(ScheduleStatus.Cancelled, (await db.Bookings.FirstAsync()).Status);
    }

    // ── PaymentWebhookService ──────────────────────────────────────────────

    [Fact]
    public async Task PaymentWebhookService_ValidatesEnterpriseSignatureAndEnforcesTenantIsolation()
    {
        await using var db = InMemoryGiroDbContext.Create();
        var entA = new Enterprise("Alpha", "alpha");
        var entB = new Enterprise("Beta", "beta");
        db.Enterprises.AddRange(entA, entB);
        db.EnterprisePaymentConfigs.Add(new EnterprisePaymentConfig(
            entA.Id, PaymentProviderType.Stripe, true, true, "ENC::{\"secretKey\":\"sk_a\"}", "ENC::whsec_a"));
        db.EnterprisePaymentConfigs.Add(new EnterprisePaymentConfig(
            entB.Id, PaymentProviderType.Stripe, true, true, "ENC::{\"secretKey\":\"sk_b\"}", "ENC::whsec_b"));

        var orderB = Guid.NewGuid();
        var txB = new PaymentTransaction(entB.Id, orderB, PaymentProviderType.Stripe, 100m, "USD", "cs_b", "https://pay/b");
        db.PaymentTransactions.Add(txB);
        await db.SaveChangesAsync();

        var payload = new PaymentWebhookPayload("{}", new Dictionary<string, string>(), new Dictionary<string, string>());

        // Invalid signature rejected.
        var badSigService = new PaymentWebhookService(
            db,
            new StubPaymentGatewayResolver(new StubPaymentGateway(onHandleWebhook: _ =>
                new PaymentWebhookVerificationResult(false, false, null, null, null, null, "Bad sig"))),
            new PrefixSecretProtector(), NullLogger<PaymentWebhookService>.Instance);
        Assert.True((await badSigService.ProcessWebhookAsync("alpha", PaymentProviderType.Stripe, payload, CancellationToken.None)).IsFailure);

        // Tenant A webhook cannot approve Tenant B's transaction.
        var crossTenantService = new PaymentWebhookService(
            db,
            new StubPaymentGatewayResolver(new StubPaymentGateway(onHandleWebhook: _ =>
                new PaymentWebhookVerificationResult(true, true, PaymentStatus.Approved, orderB, "cs_b", "pi_b", null))),
            new PrefixSecretProtector(), NullLogger<PaymentWebhookService>.Instance);
        var crossRes = await crossTenantService.ProcessWebhookAsync("alpha", PaymentProviderType.Stripe, payload, CancellationToken.None);
        Assert.True(crossRes.IsSuccess);
        Assert.Equal(PaymentStatus.Pending, (await db.PaymentTransactions.FirstAsync(t => t.Id == txB.Id)).Status);

        // Tenant B webhook approves Tenant B's transaction.
        var validRes = await crossTenantService.ProcessWebhookAsync("beta", PaymentProviderType.Stripe, payload, CancellationToken.None);
        Assert.True(validRes.IsSuccess);
        var reloaded = await db.PaymentTransactions.FirstAsync(t => t.Id == txB.Id);
        Assert.Equal(PaymentStatus.Approved, reloaded.Status);
        Assert.Equal("pi_b", reloaded.ExternalTransactionId);
    }

    // ── AgentChatService ───────────────────────────────────────────────────

    [Fact]
    public async Task AgentChatService_ExecutesToolLoopCreatesOrderAndPersistsTranscript()
    {
        await using var db = InMemoryGiroDbContext.Create();
        var enterprise = new Enterprise("Vista", "vista", "USD", "UTC", PaymentProviderType.Stripe);
        enterprise.SetAgentConfiguration(new AgentConfiguration(enterprise.Id, "Luna", "Guide", "Sell tours"));
        db.Enterprises.Add(enterprise);
        db.EnterprisePaymentConfigs.Add(new EnterprisePaymentConfig(
            enterprise.Id, PaymentProviderType.Stripe, true, true, "ENC::{\"secretKey\":\"sk_test\"}"));

        var offering = new Offering(enterprise.Id, OfferingType.Service, "GUIDE", "City Tour", "Walk", 50m, "USD", requiresScheduling: false, stockQuantity: 10);
        db.Offerings.Add(offering);
        await db.SaveChangesAsync();

        var ai = new QueuedAiAgentClient(
            new AgentModelResponse(null, [new AgentFunctionCall("list_offerings", ParseJson("{}"))], "STOP"),
            new AgentModelResponse(null, [new AgentFunctionCall("create_order_and_payment_link",
                ParseJson($"{{\"offering_id\":\"{offering.Id}\",\"quantity\":2,\"customer_name\":\"Ana\",\"customer_email\":\"ana@example.com\"}}"))], "STOP"),
            new AgentModelResponse("Here is your checkout link!", [], "STOP"));

        var workflow = new SalesWorkflowService(
            db, new StubPaymentGatewayResolver(new StubPaymentGateway(PaymentProviderType.Stripe)),
            new PrefixSecretProtector(), new FixedPublicUrlProvider(), NullLogger<SalesWorkflowService>.Instance);

        var chatService = new AgentChatService(db, ai, workflow, NullLogger<AgentChatService>.Instance);

        Assert.True((await chatService.ChatAsync("vista", new AgentChatRequest("   "), CancellationToken.None)).IsFailure);
        Assert.True((await chatService.ChatAsync("unknown", new AgentChatRequest("Hi"), CancellationToken.None)).IsFailure);

        var response = await chatService.ChatAsync("vista", new AgentChatRequest("Book 2 city tours"), CancellationToken.None);
        Assert.True(response.IsSuccess);
        Assert.Equal("Here is your checkout link!", response.Value!.Reply);
        Assert.NotNull(response.Value.CreatedOrderId);
        Assert.StartsWith("https://checkout.test/", response.Value.CheckoutUrl);
        Assert.Equal("Stripe", response.Value.PaymentProvider);
        Assert.Equal(new[] { "list_offerings", "create_order_and_payment_link" }, response.Value.ToolsExecuted);

        var transcript = await db.ConversationMessages.OrderBy(m => m.CreatedAtUtc).ToListAsync();
        Assert.Contains(transcript, m => m.Role == "user");
        Assert.Contains(transcript, m => m.Role == "tool" && m.ToolName == "list_offerings");
        Assert.Contains(transcript, m => m.Role == "tool" && m.ToolName == "create_order_and_payment_link");
        Assert.Contains(transcript, m => m.Role == "model");
    }

    // ── Event Handlers ─────────────────────────────────────────────────────

    [Fact]
    public async Task EventHandlers_HandleNoBookingOrderMissingOrderLateFailureAndSigningSecret()
    {
        await using var db = InMemoryGiroDbContext.Create();
        var enterprise = new Enterprise("Shop", "shop", notificationWebhookUrl: "https://shop.example/hook");
        enterprise.UpdateProfile("Shop", "USD", "UTC", PaymentProviderType.Stripe, "https://shop.example/hook", "ENC::sign_123");
        var order = new SaleOrder(enterprise.Id, null, "Ana", "ana@example.com", null, "USD", PaymentProviderType.Stripe);
        order.AddItem(Guid.NewGuid(), "T-Shirt", 1, 25m);
        order.SubmitForPayment();

        db.Enterprises.Add(enterprise);
        db.SaleOrders.Add(order);
        await db.SaveChangesAsync();

        var notifier = new SpyNotificationDispatcher();
        var approvedHandler = new PaymentApprovedEventHandler(
            db, notifier, new PrefixSecretProtector(), NullLogger<PaymentApprovedEventHandler>.Instance);

        // Missing order handled safely without throwing or notifying.
        await approvedHandler.HandleAsync(new PaymentApprovedEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, enterprise.Id, Guid.NewGuid(), Guid.NewGuid(),
            PaymentProviderType.Stripe, "pi_missing", 25m, "USD"));
        Assert.Empty(notifier.Dispatched);

        // Order without bookings becomes Paid (not Scheduled) and dispatches with decrypted signing secret.
        await approvedHandler.HandleAsync(new PaymentApprovedEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, enterprise.Id, order.Id, Guid.NewGuid(),
            PaymentProviderType.Stripe, "pi_ok", 25m, "USD"));
        Assert.Equal(OrderStatus.Paid, (await db.SaleOrders.FirstAsync(o => o.Id == order.Id)).Status);
        var notification = Assert.Single(notifier.Dispatched);
        Assert.Equal("sign_123", notification.SigningSecret);

        // Late PaymentFailedEvent must NOT cancel an already paid order.
        var failedHandler = new PaymentFailedEventHandler(db, NullLogger<PaymentFailedEventHandler>.Instance);
        await failedHandler.HandleAsync(new PaymentFailedEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, enterprise.Id, order.Id, Guid.NewGuid(),
            PaymentProviderType.Stripe, "Delayed timeout"));
        Assert.Equal(OrderStatus.Paid, (await db.SaleOrders.FirstAsync(o => o.Id == order.Id)).Status);

        // OrderCreatedEventHandler executes cleanly.
        var createdHandler = new OrderCreatedEventHandler(NullLogger<OrderCreatedEventHandler>.Instance);
        await createdHandler.HandleAsync(new OrderCreatedEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, enterprise.Id, order.Id, "ana@example.com", 25m, "USD", PaymentProviderType.Stripe));
    }

    // ── ExpiredOrderService ────────────────────────────────────────────────

    [Fact]
    public async Task ExpiredOrderService_ReleasesOnlyExpiredPendingOrdersAndPreservesActiveOrPaidOrders()
    {
        await using var db = InMemoryGiroDbContext.Create();
        var enterprise = new Enterprise("Vista", "vista", "USD", "UTC", PaymentProviderType.Stripe);
        var offering = new Offering(enterprise.Id, OfferingType.Trip, "TR-EXP", "Tour", "Desc", 100m, "USD", true, stockQuantity: 10);
        var slot = new ScheduleSlot(enterprise.Id, offering.Id, DateTimeOffset.UtcNow.AddDays(5), DateTimeOffset.UtcNow.AddDays(6), capacity: 10);

        // 1. Expired pending order (2 spots, 2 stock held).
        offering.ReserveStock(2);
        slot.Reserve(2);
        var expiredOrder = new SaleOrder(enterprise.Id, null, "Expired User", "exp@example.com", null, "USD", PaymentProviderType.Stripe);
        expiredOrder.AddItem(offering.Id, offering.Name, 2, 100m);
        expiredOrder.SubmitForPayment(TimeSpan.FromMinutes(15));
        var expiredBooking = new Booking(enterprise.Id, expiredOrder.Id, offering.Id, slot.Id, "Expired User", "exp@example.com", slot.StartAtUtc, slot.EndAtUtc, 2);

        // 2. Active (not yet expired) pending order (1 spot, 1 stock held).
        offering.ReserveStock(1);
        slot.Reserve(1);
        var activeOrder = new SaleOrder(enterprise.Id, null, "Active User", "act@example.com", null, "USD", PaymentProviderType.Stripe);
        activeOrder.AddItem(offering.Id, offering.Name, 1, 100m);
        activeOrder.SubmitForPayment(TimeSpan.FromHours(2));
        var activeBooking = new Booking(enterprise.Id, activeOrder.Id, offering.Id, slot.Id, "Active User", "act@example.com", slot.StartAtUtc, slot.EndAtUtc, 1);

        // 3. Already paid order (must never expire).
        offering.ReserveStock(1);
        slot.Reserve(1);
        var paidOrder = new SaleOrder(enterprise.Id, null, "Paid User", "paid@example.com", null, "USD", PaymentProviderType.Stripe);
        paidOrder.AddItem(offering.Id, offering.Name, 1, 100m);
        paidOrder.SubmitForPayment(TimeSpan.FromMinutes(1));
        paidOrder.MarkPaid();

        db.Enterprises.Add(enterprise);
        db.Offerings.Add(offering);
        db.ScheduleSlots.Add(slot);
        db.SaleOrders.AddRange(expiredOrder, activeOrder, paidOrder);
        db.Bookings.AddRange(expiredBooking, activeBooking);
        await db.SaveChangesAsync();

        var service = new ExpiredOrderService(db, NullLogger<ExpiredOrderService>.Instance);
        var expiredCount = await service.ExpirePendingOrdersAsync(DateTimeOffset.UtcNow.AddMinutes(20));

        Assert.Equal(1, expiredCount);
        Assert.Equal(OrderStatus.Cancelled, (await db.SaleOrders.FirstAsync(o => o.Id == expiredOrder.Id)).Status);
        Assert.Equal(ScheduleStatus.Cancelled, (await db.Bookings.FirstAsync(b => b.Id == expiredBooking.Id)).Status);
        Assert.Equal(OrderStatus.PendingPayment, (await db.SaleOrders.FirstAsync(o => o.Id == activeOrder.Id)).Status);
        Assert.Equal(ScheduleStatus.Tentative, (await db.Bookings.FirstAsync(b => b.Id == activeBooking.Id)).Status);
        Assert.Equal(OrderStatus.Paid, (await db.SaleOrders.FirstAsync(o => o.Id == paidOrder.Id)).Status);
        Assert.Equal(8, (await db.Offerings.FirstAsync(o => o.Id == offering.Id)).StockQuantity);
        Assert.Equal(2, (await db.ScheduleSlots.FirstAsync(s => s.Id == slot.Id)).ReservedCount);
    }

    private static JsonElement ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
