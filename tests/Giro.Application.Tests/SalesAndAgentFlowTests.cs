using System.Security.Cryptography;
using System.Text;
using Giro.Application.Common.Interfaces;
using Giro.Application.Common.Models;
using Giro.Application.EventHandlers;
using Giro.Application.Features.Sales;
using Giro.Domain.Entities;
using Giro.Domain.Enums;
using Giro.Domain.Events;
using Giro.Infrastructure.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Giro.Application.Tests;

public sealed class SalesAndAgentFlowTests
{
    [Fact]
    public async Task CreateSaleAndCheckout_ReservesSlotAndReturnsCheckoutUrl()
    {
        await using var db = CreateDb();
        var enterprise = new Enterprise("Vista Travels", "vista-travels", "USD", "UTC", PaymentProviderType.Stripe);
        db.Enterprises.Add(enterprise);
        db.EnterprisePaymentConfigs.Add(new EnterprisePaymentConfig(
            enterprise.Id, PaymentProviderType.Stripe, true, true, "{\"secretKey\":\"sk_test_fake\"}"));

        var trip = new Offering(
            enterprise.Id, OfferingType.Trip, "TRIP-RIO", "Rio Weekend Tour",
            "3-day guided tour", 450m, "USD", requiresScheduling: true);
        db.Offerings.Add(trip);

        var slot = new ScheduleSlot(
            enterprise.Id, trip.Id,
            DateTimeOffset.UtcNow.AddDays(10),
            DateTimeOffset.UtcNow.AddDays(13),
            capacity: 4, priceOverride: 420m, label: "Next Friday");
        db.ScheduleSlots.Add(slot);
        await db.SaveChangesAsync();

        var service = new SalesWorkflowService(
            db,
            new FakeGatewayResolver(),
            new PassThroughProtector(),
            new FakePublicUrlProvider(),
            NullLogger<SalesWorkflowService>.Instance);

        var result = await service.CreateSaleAndCheckoutAsync(new CreateSaleAndCheckoutRequest(
            enterprise.Id, null, trip.Id, 2, "Ana Silva", "ana@example.com", ScheduleSlotId: slot.Id),
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(840m, result.Value!.TotalAmount);
        Assert.Equal(OrderStatus.PendingPayment, result.Value.Status);
        Assert.StartsWith("https://checkout.test/", result.Value.CheckoutUrl);

        var updatedSlot = await db.ScheduleSlots.FirstAsync(s => s.Id == slot.Id);
        Assert.Equal(2, updatedSlot.ReservedCount);
        Assert.Equal(2, updatedSlot.AvailableCapacity);
    }

    [Fact]
    public async Task PaymentApprovedEventHandler_MarksOrderPaidConfirmsBookingAndNotifiesEnterprise()
    {
        await using var db = CreateDb();
        var enterprise = new Enterprise(
            "Sol Hotel", "sol-hotel", "BRL", "America/Sao_Paulo",
            PaymentProviderType.MercadoPago, "https://enterprise.example/webhook");
        var room = new Offering(
            enterprise.Id, OfferingType.Hotel, "SUITE-01", "Ocean Suite",
            "Sea view", 600m, "BRL", requiresScheduling: true);
        var order = new SaleOrder(
            enterprise.Id, null, "Carlos Souza", "carlos@example.com", null,
            "BRL", PaymentProviderType.MercadoPago);
        order.AddItem(room.Id, room.Name, 1, 600m);
        order.SubmitForPayment();

        var booking = new Booking(
            enterprise.Id, order.Id, room.Id, null, "Carlos Souza", "carlos@example.com",
            DateTimeOffset.UtcNow.AddDays(5), DateTimeOffset.UtcNow.AddDays(6), 1);

        db.Enterprises.Add(enterprise);
        db.Offerings.Add(room);
        db.SaleOrders.Add(order);
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();

        var notifier = new SpyNotificationDispatcher();
        var handler = new PaymentApprovedEventHandler(
            db, notifier, new PassThroughProtector(), NullLogger<PaymentApprovedEventHandler>.Instance);

        await handler.HandleAsync(new PaymentApprovedEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, enterprise.Id, order.Id, Guid.NewGuid(),
            PaymentProviderType.MercadoPago, "MP-999", 600m, "BRL"));

        var reloadedOrder = await db.SaleOrders.Include(o => o.Bookings).FirstAsync(o => o.Id == order.Id);
        Assert.Equal(OrderStatus.Scheduled, reloadedOrder.Status);
        Assert.NotNull(reloadedOrder.PaidAtUtc);
        Assert.Equal(ScheduleStatus.Confirmed, reloadedOrder.Bookings.Single().Status);
        Assert.Single(notifier.DispatchedEvents);
        Assert.Equal("sale.paid_and_scheduled", notifier.DispatchedEvents[0]);
    }

    [Fact]
    public async Task PaymentFailedEventHandler_ReleasesSlotAndStockAndCancelsOrder()
    {
        await using var db = CreateDb();
        var enterprise = new Enterprise("Peak Gear", "peak-gear", "USD", "UTC", PaymentProviderType.PayPal);
        var product = new Offering(enterprise.Id, OfferingType.Service, "GUIDE-1", "Kayak Lesson", "2h lesson", 80m, "USD", true, stockQuantity: 10);
        product.ReserveStock(2);
        var slot = new ScheduleSlot(enterprise.Id, product.Id, DateTimeOffset.UtcNow.AddDays(2), DateTimeOffset.UtcNow.AddDays(2).AddHours(2), 5);
        slot.Reserve(2);
        var order = new SaleOrder(enterprise.Id, null, "Maya Lin", "maya@example.com", null, "USD", PaymentProviderType.PayPal);
        order.AddItem(product.Id, product.Name, 2, 80m);
        order.SubmitForPayment();
        var booking = new Booking(enterprise.Id, order.Id, product.Id, slot.Id, "Maya Lin", "maya@example.com", slot.StartAtUtc, slot.EndAtUtc, 2);

        db.Enterprises.Add(enterprise);
        db.Offerings.Add(product);
        db.ScheduleSlots.Add(slot);
        db.SaleOrders.Add(order);
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();

        var handler = new PaymentFailedEventHandler(db, NullLogger<PaymentFailedEventHandler>.Instance);
        await handler.HandleAsync(new PaymentFailedEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, enterprise.Id, order.Id, Guid.NewGuid(),
            PaymentProviderType.PayPal, "Payment declined"));

        Assert.Equal(10, (await db.Offerings.FirstAsync(o => o.Id == product.Id)).StockQuantity);
        Assert.Equal(0, (await db.ScheduleSlots.FirstAsync(s => s.Id == slot.Id)).ReservedCount);
        Assert.Equal(OrderStatus.Cancelled, (await db.SaleOrders.FirstAsync(o => o.Id == order.Id)).Status);
        Assert.Equal(ScheduleStatus.Cancelled, (await db.Bookings.FirstAsync(b => b.Id == booking.Id)).Status);
    }

    [Fact]
    public void StripeWebhookSignature_ValidatesMatchingHmacAndRejectsTampering()
    {
        const string secret = "whsec_test_secret";
        const string timestamp = "1735000000";
        const string body = "{\"id\":\"evt_1\",\"type\":\"checkout.session.completed\"}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var sig = Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{timestamp}.{body}")));
        var header = $"t={timestamp},v1={sig}";

        Assert.True(StripePaymentGateway.VerifySignature(body, header, secret));
        Assert.False(StripePaymentGateway.VerifySignature(body + " ", header, secret));
    }

    [Fact]
    public void MercadoPagoWebhookSignature_ValidatesMatchingHmacAndRejectsTampering()
    {
        const string secret = "mp_test_secret";
        const string dataId = "123456";
        const string requestId = "req-abc";
        const string ts = "1735000000";
        var manifest = $"id:{dataId};request-id:{requestId};ts:{ts};";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var sig = Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes(manifest)));
        var header = $"ts={ts},v1={sig}";

        Assert.True(MercadoPagoPaymentGateway.VerifySignature(dataId, requestId, header, secret));
        Assert.False(MercadoPagoPaymentGateway.VerifySignature("999999", requestId, header, secret));
    }

    private static TestGiroDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<TestGiroDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new TestGiroDbContext(options);
    }

    private sealed class TestGiroDbContext(DbContextOptions<TestGiroDbContext> options) : DbContext(options), IGiroDbContext
    {
        public DbSet<Enterprise> Enterprises => Set<Enterprise>();
        public DbSet<AgentConfiguration> AgentConfigurations => Set<AgentConfiguration>();
        public DbSet<EnterprisePaymentConfig> EnterprisePaymentConfigs => Set<EnterprisePaymentConfig>();
        public DbSet<Offering> Offerings => Set<Offering>();
        public DbSet<ScheduleSlot> ScheduleSlots => Set<ScheduleSlot>();
        public DbSet<Conversation> Conversations => Set<Conversation>();
        public DbSet<ConversationMessage> ConversationMessages => Set<ConversationMessage>();
        public DbSet<SaleOrder> SaleOrders => Set<SaleOrder>();
        public DbSet<SaleOrderItem> SaleOrderItems => Set<SaleOrderItem>();
        public DbSet<Booking> Bookings => Set<Booking>();
        public DbSet<PaymentTransaction> PaymentTransactions => Set<PaymentTransaction>();
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
        public DbSet<ProcessedEvent> ProcessedEvents => Set<ProcessedEvent>();
        public DbSet<AppUser> AppUsers => Set<AppUser>();
        public DbSet<EnterpriseMembership> EnterpriseMemberships => Set<EnterpriseMembership>();
        public DbSet<EnterpriseInvitation> EnterpriseInvitations => Set<EnterpriseInvitation>();
        public DbSet<EnterpriseVerification> EnterpriseVerifications => Set<EnterpriseVerification>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<SaleOrder>(builder =>
            {
                builder.HasMany(o => o.Items)
                    .WithOne()
                    .HasForeignKey(i => i.OrderId)
                    .OnDelete(DeleteBehavior.Cascade);

                builder.HasMany(o => o.Bookings)
                    .WithOne()
                    .HasForeignKey(b => b.OrderId)
                    .OnDelete(DeleteBehavior.Cascade);

                builder.HasMany(o => o.Payments)
                    .WithOne()
                    .HasForeignKey(p => p.OrderId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<ProcessedEvent>().HasKey(e => e.EventId);
        }
    }

    private sealed class PassThroughProtector : ISecretProtector
    {
        public string Protect(string plaintext) => plaintext;
        public string Unprotect(string ciphertext) => ciphertext;
    }

    private sealed class FakePublicUrlProvider : IPublicUrlProvider
    {
        public string BaseUrl => "https://giro.test";
    }

    private sealed class FakeGatewayResolver : IPaymentGatewayResolver
    {
        public IPaymentGateway Resolve(PaymentProviderType provider) => new FakePaymentGateway(provider);
    }

    private sealed class FakePaymentGateway(PaymentProviderType provider) : IPaymentGateway
    {
        public PaymentProviderType Provider => provider;

        public Task<CreateCheckoutResult> CreateCheckoutAsync(
            PaymentGatewayContext context,
            CreateCheckoutRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new CreateCheckoutResult($"ref_{request.OrderId:N}", $"https://checkout.test/{request.OrderId}"));

        public Task<PaymentWebhookVerificationResult> HandleWebhookAsync(
            PaymentGatewayContext context,
            PaymentWebhookPayload payload,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new PaymentWebhookVerificationResult(true, false, null, null, null, null, null));
    }

    private sealed class SpyNotificationDispatcher : INotificationDispatcher
    {
        public List<string> DispatchedEvents { get; } = [];

        public Task DispatchAsync(string webhookUrl, string? signingSecret, string eventType, object payload, CancellationToken cancellationToken = default)
        {
            DispatchedEvents.Add(eventType);
            return Task.CompletedTask;
        }
    }
}
