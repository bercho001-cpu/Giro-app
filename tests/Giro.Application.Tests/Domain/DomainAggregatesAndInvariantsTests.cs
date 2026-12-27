using Giro.Domain.Entities;
using Giro.Domain.Enums;
using Giro.Domain.Events;
using Xunit;

namespace Giro.Application.Tests.Domain;

/// <summary>
/// Domain layer tests grounded in Implementing Domain-Driven Design (Vaughn Vernon, 2013):
/// verifies Aggregate Root invariants, Entity lifecycle transitions, Value normalization,
/// idempotent state changes, and Domain Event publication/clearing.
/// </summary>
public sealed class DomainAggregatesAndInvariantsTests
{
    // ── Enterprise Aggregate ───────────────────────────────────────────────

    [Fact]
    public void Enterprise_Creation_NormalizesValuesAndRaisesEnterpriseCreatedEvent()
    {
        var enterprise = new Enterprise(
            "  Vista Travels  ",
            "  Vista-Travels  ",
            " brl ",
            "   ",
            PaymentProviderType.MercadoPago,
            "   ");

        Assert.Equal("Vista Travels", enterprise.Name);
        Assert.Equal("vista-travels", enterprise.Slug);
        Assert.Equal("BRL", enterprise.DefaultCurrency);
        Assert.Equal("UTC", enterprise.Timezone);
        Assert.Equal(PaymentProviderType.MercadoPago, enterprise.DefaultPaymentProvider);
        Assert.Null(enterprise.NotificationWebhookUrl);
        Assert.True(enterprise.IsActive);

        var createdEvent = Assert.Single(enterprise.DomainEvents.OfType<EnterpriseCreatedEvent>());
        Assert.Equal("enterprise.created", createdEvent.RoutingKey);
        Assert.Equal(enterprise.Id, createdEvent.EnterpriseId);
        Assert.Equal("vista-travels", createdEvent.Slug);
        Assert.Equal("Vista Travels", createdEvent.Name);

        enterprise.ClearDomainEvents();
        Assert.Empty(enterprise.DomainEvents);
    }

    [Theory]
    [InlineData("", "valid-slug")]
    [InlineData("   ", "valid-slug")]
    [InlineData("Valid Name", "")]
    [InlineData("Valid Name", "   ")]
    public void Enterprise_Creation_RejectsBlankNameOrSlug(string name, string slug)
    {
        Assert.Throws<ArgumentException>(() => new Enterprise(name, slug));
    }

    [Fact]
    public void Enterprise_UpdateProfile_PreservesExistingSigningSecretWhenNullPassed()
    {
        var enterprise = new Enterprise("Acme", "acme", notificationWebhookUrl: "https://old.example/hook");
        enterprise.UpdateProfile("Acme Corp", "eur", "Europe/Berlin", PaymentProviderType.PayPal, "https://new.example/hook", "ENC::secret1");
        Assert.Equal("ENC::secret1", enterprise.WebhookSigningSecretProtected);

        enterprise.UpdateProfile("Acme Corp 2", "usd", "UTC", PaymentProviderType.Stripe, "  ", webhookSigningSecretProtected: null);

        Assert.Equal("Acme Corp 2", enterprise.Name);
        Assert.Equal("USD", enterprise.DefaultCurrency);
        Assert.Null(enterprise.NotificationWebhookUrl);
        Assert.Equal("ENC::secret1", enterprise.WebhookSigningSecretProtected);
    }

    [Fact]
    public void Enterprise_SetAgentConfiguration_RaisesAgentConfiguredEvent()
    {
        var enterprise = new Enterprise("Vista", "vista");
        enterprise.ClearDomainEvents();

        var agent = new AgentConfiguration(enterprise.Id, "Luna", "Warm guide", "Help travelers", "gemini-2.5-flash");
        enterprise.SetAgentConfiguration(agent);

        Assert.Same(agent, enterprise.AgentConfiguration);
        var evt = Assert.Single(enterprise.DomainEvents.OfType<AgentConfiguredEvent>());
        Assert.Equal("enterprise.agent_configured", evt.RoutingKey);
        Assert.Equal("gemini-2.5-flash", evt.ModelName);
    }

    // ── AgentConfiguration Entity ──────────────────────────────────────────

    [Fact]
    public void AgentConfiguration_RejectsBlankNameAndClampsTemperatureAndDefaults()
    {
        Assert.Throws<ArgumentException>(() =>
            new AgentConfiguration(Guid.NewGuid(), "   ", "persona", "instructions"));

        var tooLow = new AgentConfiguration(
            Guid.NewGuid(), "  Luna  ", "  Friendly  ", "  Sell tours  ",
            modelName: "  ", temperature: -1.5, language: " ",
            greetingMessage: " ", bookingPolicy: " ", successRedirectUrl: "", cancelRedirectUrl: null);

        Assert.Equal("Luna", tooLow.AgentName);
        Assert.Equal("gemini-2.5-flash", tooLow.ModelName);
        Assert.Equal(0.0, tooLow.Temperature);
        Assert.Equal("en", tooLow.Language);
        Assert.Null(tooLow.GreetingMessage);
        Assert.Null(tooLow.BookingPolicy);
        Assert.Null(tooLow.SuccessRedirectUrl);
        Assert.Null(tooLow.CancelRedirectUrl);

        tooLow.Update("Luna", "Friendly", "Sell tours", "gemini-2.5-flash", 5.0, "pt-BR", "Hi", "48h", null, null);
        Assert.Equal(2.0, tooLow.Temperature);
        Assert.Equal("pt-BR", tooLow.Language);
    }

    // ── Offering Aggregate ─────────────────────────────────────────────────

    [Fact]
    public void Offering_CreationAndUpdate_EnforceInvariantsNormalizeAndRaiseEvents()
    {
        Assert.Throws<ArgumentException>(() =>
            new Offering(Guid.NewGuid(), OfferingType.Trip, "SKU1", "  ", "desc", 10m, "usd", true));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new Offering(Guid.NewGuid(), OfferingType.Trip, "SKU1", "Trip", "desc", -0.01m, "usd", true));

        var autoSku = new Offering(Guid.NewGuid(), OfferingType.Trip, "", "Rio Tour", "Guided", 100m, " brl ", true);
        Assert.StartsWith("SKU-", autoSku.Sku);
        Assert.Equal("BRL", autoSku.Currency);
        Assert.Equal("{}", autoSku.CustomAttributesJson);
        Assert.Single(autoSku.DomainEvents.OfType<OfferingUpsertedEvent>());

        autoSku.ClearDomainEvents();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            autoSku.Update(OfferingType.Trip, "Rio Tour", "Guided", -5m, "BRL", true, 5, null, null, true));

        autoSku.Update(OfferingType.Hotel, "Rio Hotel", "Suite", 250m, "usd", true, 10, "{\"stars\":5}", "https://img", false);
        Assert.Equal(OfferingType.Hotel, autoSku.Type);
        Assert.Equal("USD", autoSku.Currency);
        Assert.False(autoSku.IsActive);

        var updatedEvent = Assert.Single(autoSku.DomainEvents.OfType<OfferingUpsertedEvent>());
        Assert.Equal("offering.upserted", updatedEvent.RoutingKey);
        Assert.Equal(250m, updatedEvent.BasePrice);
    }

    [Fact]
    public void Offering_StockInvariants_ProtectAgainstOversellingAndSupportUnlimitedStock()
    {
        var unlimited = new Offering(Guid.NewGuid(), OfferingType.Service, "SVC-1", "Consulting", "1h", 120m, "USD", true, stockQuantity: null);
        Assert.True(unlimited.HasSufficientStock(1_000_000));
        unlimited.ReserveStock(50);
        unlimited.ReleaseStock(50);
        Assert.Null(unlimited.StockQuantity);

        var limited = new Offering(Guid.NewGuid(), OfferingType.Service, "SVC-2", "Workshop", "2h", 80m, "USD", true, stockQuantity: 3);
        Assert.Throws<ArgumentOutOfRangeException>(() => limited.ReserveStock(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => limited.ReserveStock(-2));
        Assert.Throws<InvalidOperationException>(() => limited.ReserveStock(4));
        Assert.Equal(3, limited.StockQuantity); // invariant preserved after failed reserve

        limited.ReserveStock(2);
        Assert.Equal(1, limited.StockQuantity);
        Assert.False(limited.HasSufficientStock(2));

        limited.ReleaseStock(0); // safe no-op
        limited.ReleaseStock(-3); // safe no-op
        limited.ReleaseStock(2);
        Assert.Equal(3, limited.StockQuantity);
    }

    // ── ScheduleSlot Entity ────────────────────────────────────────────────

    [Fact]
    public void ScheduleSlot_Invariants_EnforceValidWindowAndCapacityAndNeverGoNegative()
    {
        var start = new DateTimeOffset(2027, 2, 1, 12, 0, 0, TimeSpan.FromHours(-3));
        var end = start.AddHours(2);

        Assert.Throws<ArgumentException>(() => new ScheduleSlot(Guid.NewGuid(), Guid.NewGuid(), start, start, 5));
        Assert.Throws<ArgumentException>(() => new ScheduleSlot(Guid.NewGuid(), Guid.NewGuid(), end, start, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ScheduleSlot(Guid.NewGuid(), Guid.NewGuid(), start, end, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ScheduleSlot(Guid.NewGuid(), Guid.NewGuid(), start, end, -1));

        var slot = new ScheduleSlot(Guid.NewGuid(), Guid.NewGuid(), start, end, capacity: 3, priceOverride: 99m, label: "  Morning  ");
        Assert.Equal(TimeSpan.Zero, slot.StartAtUtc.Offset);
        Assert.Equal(TimeSpan.Zero, slot.EndAtUtc.Offset);
        Assert.Equal("Morning", slot.Label);
        Assert.False(slot.CanReserve(0));
        Assert.False(slot.CanReserve(4));
        Assert.True(slot.CanReserve(3));

        slot.Reserve(2);
        Assert.Equal(2, slot.ReservedCount);
        Assert.Equal(1, slot.AvailableCapacity);
        Assert.Throws<InvalidOperationException>(() => slot.Reserve(2));
        Assert.Equal(2, slot.ReservedCount); // state unchanged after rejected reserve

        slot.Release(0);
        slot.Release(10); // clamped to 0
        Assert.Equal(0, slot.ReservedCount);
        Assert.Equal(3, slot.AvailableCapacity);
    }

    // ── SaleOrder Aggregate ────────────────────────────────────────────────

    [Fact]
    public void SaleOrder_InvariantsAndLifecycle_EnforcePaymentAndCancellationRules()
    {
        Assert.Throws<ArgumentException>(() =>
            new SaleOrder(Guid.NewGuid(), null, " ", "a@b.com", null, "USD", PaymentProviderType.Stripe));
        Assert.Throws<ArgumentException>(() =>
            new SaleOrder(Guid.NewGuid(), null, "Ana", " ", null, "USD", PaymentProviderType.Stripe));

        var order = new SaleOrder(Guid.NewGuid(), null, "  Ana Silva ", "  ANA@Example.COM ", " +5511999 ", " brl ", PaymentProviderType.Stripe);
        Assert.Equal(OrderStatus.Draft, order.Status);
        Assert.Equal("ana@example.com", order.CustomerEmail);
        Assert.Equal("BRL", order.Currency);

        Assert.Throws<InvalidOperationException>(() => order.SubmitForPayment()); // empty order invariant
        Assert.Throws<ArgumentOutOfRangeException>(() => order.AddItem(Guid.NewGuid(), "Tour", 0, 100m));
        Assert.Throws<ArgumentOutOfRangeException>(() => order.AddItem(Guid.NewGuid(), "Tour", 1, -1m));

        order.AddItem(Guid.NewGuid(), "Tour", 2, 150m);
        order.AddItem(Guid.NewGuid(), "Transfer", 1, 50m);
        Assert.Equal(350m, order.TotalAmount);

        order.SubmitForPayment();
        Assert.Equal(OrderStatus.PendingPayment, order.Status);
        Assert.NotNull(order.ExpiresAtUtc);
        Assert.False(order.IsExpired(DateTimeOffset.UtcNow));
        Assert.True(order.IsExpired(order.ExpiresAtUtc!.Value.AddSeconds(1)));
        var createdEvt = Assert.Single(order.DomainEvents.OfType<OrderCreatedEvent>());
        Assert.Equal("order.created", createdEvt.RoutingKey);
        Assert.Equal(350m, createdEvt.TotalAmount);

        order.AttachCheckoutUrl("https://pay.test/1");
        Assert.Equal("https://pay.test/1", order.CheckoutUrl);

        order.MarkPaid();
        Assert.Null(order.ExpiresAtUtc);
        Assert.False(order.IsExpired(DateTimeOffset.UtcNow.AddDays(30)));
        var firstPaidAt = order.PaidAtUtc;
        Assert.NotNull(firstPaidAt);
        order.MarkPaid(); // idempotent
        Assert.Equal(firstPaidAt, order.PaidAtUtc);

        order.MarkScheduled();
        Assert.Equal(OrderStatus.Scheduled, order.Status);
        order.MarkPaid(); // must not regress Scheduled -> Paid
        Assert.Equal(OrderStatus.Scheduled, order.Status);
        Assert.Throws<InvalidOperationException>(() => order.Cancel()); // cannot cancel scheduled order without refund

        order.MarkRefunded();
        Assert.Equal(OrderStatus.Refunded, order.Status);
    }

    [Fact]
    public void SaleOrder_Cancel_AllowedInDraftAndPendingPaymentAndBlockedAfterPaid()
    {
        var draftOrder = new SaleOrder(Guid.NewGuid(), null, "Bob", "bob@example.com", null, "USD", PaymentProviderType.Stripe);
        draftOrder.Cancel();
        Assert.Equal(OrderStatus.Cancelled, draftOrder.Status);

        var paidOrder = new SaleOrder(Guid.NewGuid(), null, "Bob", "bob@example.com", null, "USD", PaymentProviderType.Stripe);
        paidOrder.AddItem(Guid.NewGuid(), "Item", 1, 10m);
        paidOrder.SubmitForPayment();
        paidOrder.MarkPaid();
        Assert.Throws<InvalidOperationException>(() => paidOrder.Cancel());
    }

    // ── Booking Aggregate ──────────────────────────────────────────────────

    [Fact]
    public void Booking_InvariantsAndEvents_AreIdempotentOnConfirmAndCancel()
    {
        var start = DateTimeOffset.UtcNow.AddDays(3);
        var end = start.AddHours(2);

        Assert.Throws<ArgumentException>(() =>
            new Booking(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, "Ana", "ana@example.com", start, start, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new Booking(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, "Ana", "ana@example.com", start, end, 0));

        var booking = new Booking(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), " Ana ", " ANA@X.COM ", start, end, 2);
        Assert.Equal(ScheduleStatus.Tentative, booking.Status);
        Assert.Equal("ana@x.com", booking.CustomerEmail);
        var heldEvt = Assert.Single(booking.DomainEvents.OfType<BookingHeldEvent>());
        Assert.Equal("booking.held", heldEvt.RoutingKey);

        booking.ClearDomainEvents();
        booking.Confirm();
        booking.Confirm(); // idempotent: no duplicate event
        Assert.Equal(ScheduleStatus.Confirmed, booking.Status);
        var confirmedEvt = Assert.Single(booking.DomainEvents.OfType<BookingConfirmedEvent>());
        Assert.Equal("booking.confirmed", confirmedEvt.RoutingKey);

        booking.ClearDomainEvents();
        booking.Cancel("Customer requested");
        booking.Cancel("Duplicate cancel"); // idempotent: no duplicate event
        Assert.Equal(ScheduleStatus.Cancelled, booking.Status);
        var cancelledEvt = Assert.Single(booking.DomainEvents.OfType<BookingCancelledEvent>());
        Assert.Equal("booking.cancelled", cancelledEvt.RoutingKey);
        Assert.Equal("Customer requested", cancelledEvt.Reason);
    }

    // ── PaymentTransaction Aggregate ───────────────────────────────────────

    [Fact]
    public void PaymentTransaction_Lifecycle_IsIdempotentAndCannotFailAfterApproval()
    {
        var tx = new PaymentTransaction(
            Guid.NewGuid(), Guid.NewGuid(), PaymentProviderType.Stripe,
            199.90m, " usd ", "cs_123", "https://checkout.stripe.test/cs_123");

        Assert.Equal(PaymentStatus.Pending, tx.Status);
        Assert.Equal("USD", tx.Currency);
        var linkEvt = Assert.Single(tx.DomainEvents.OfType<PaymentLinkGeneratedEvent>());
        Assert.Equal("payment.link_generated", linkEvt.RoutingKey);

        tx.ClearDomainEvents();
        tx.MarkApproved("pi_999");
        tx.MarkApproved("pi_other"); // idempotent
        Assert.Equal(PaymentStatus.Approved, tx.Status);
        Assert.Equal("pi_999", tx.ExternalTransactionId);
        Assert.NotNull(tx.CompletedAtUtc);
        var approvedEvt = Assert.Single(tx.DomainEvents.OfType<PaymentApprovedEvent>());
        Assert.Equal("payment.approved", approvedEvt.RoutingKey);

        tx.ClearDomainEvents();
        tx.MarkFailed("Late decline webhook"); // must NOT regress Approved -> Failed
        Assert.Equal(PaymentStatus.Approved, tx.Status);
        Assert.Empty(tx.DomainEvents);

        var failedTx = new PaymentTransaction(
            Guid.NewGuid(), Guid.NewGuid(), PaymentProviderType.PayPal,
            50m, "USD", "ord_1", "https://paypal.test/1");
        failedTx.ClearDomainEvents();
        failedTx.MarkFailed("Declined");
        failedTx.MarkFailed("Declined again"); // idempotent
        Assert.Equal(PaymentStatus.Failed, failedTx.Status);
        Assert.Equal("Declined", failedTx.FailureReason);
        var failedEvt = Assert.Single(failedTx.DomainEvents.OfType<PaymentFailedEvent>());
        Assert.Equal("payment.failed", failedEvt.RoutingKey);

        failedTx.MarkRefunded();
        Assert.Equal(PaymentStatus.Refunded, failedTx.Status);
    }

    // ── Conversation Aggregate ─────────────────────────────────────────────

    [Fact]
    public void Conversation_AddMessageAndUpdateCustomer_PreserveKnownContext()
    {
        var conversation = new Conversation(Guid.NewGuid(), "  Ana  ", "  ana@example.com  ", " whatsapp:1 ");
        Assert.Equal("Ana", conversation.CustomerName);
        Assert.Equal("ana@example.com", conversation.CustomerEmail);
        Assert.Equal("whatsapp:1", conversation.ExternalChannelId);

        conversation.UpdateCustomer("  ", null);
        Assert.Equal("Ana", conversation.CustomerName);
        Assert.Equal("ana@example.com", conversation.CustomerEmail);

        var msg = conversation.AddMessage("  USER ", "Hello!", "list_offerings");
        Assert.Equal("user", msg.Role);
        Assert.Equal("list_offerings", msg.ToolName);
        Assert.Single(conversation.Messages);
    }
}
