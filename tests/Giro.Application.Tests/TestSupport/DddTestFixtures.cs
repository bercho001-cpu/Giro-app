using Giro.Application.Common.Interfaces;
using Giro.Application.Common.Models;
using Giro.Domain.Entities;
using Giro.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Giro.Application.Tests.TestSupport;

/// <summary>
/// Shared EF Core InMemory DbContext matching GiroDbContext's explicit key and FK mappings
/// (without PostgreSQL-only relational annotations such as xmin/jsonb).
/// </summary>
internal sealed class InMemoryGiroDbContext(DbContextOptions<InMemoryGiroDbContext> options)
    : DbContext(options), IGiroDbContext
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

    public static InMemoryGiroDbContext Create()
    {
        var options = new DbContextOptionsBuilder<InMemoryGiroDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new InMemoryGiroDbContext(options);
    }
}

internal sealed class PrefixSecretProtector : ISecretProtector
{
    public const string Prefix = "ENC::";

    public string Protect(string plaintext) => $"{Prefix}{plaintext}";

    public string Unprotect(string ciphertext) =>
        ciphertext.StartsWith(Prefix, StringComparison.Ordinal)
            ? ciphertext[Prefix.Length..]
            : throw new InvalidOperationException("Ciphertext was not protected by PrefixSecretProtector.");
}

internal sealed class FixedPublicUrlProvider(string baseUrl = "https://giro.test") : IPublicUrlProvider
{
    public string BaseUrl => baseUrl;
}

internal sealed class StubPaymentGatewayResolver(IPaymentGateway gateway) : IPaymentGatewayResolver
{
    public IPaymentGateway Resolve(PaymentProviderType provider) => gateway;
}

internal sealed class StubPaymentGateway(
    PaymentProviderType provider = PaymentProviderType.Stripe,
    Func<CreateCheckoutRequest, CreateCheckoutResult>? onCreateCheckout = null,
    Func<PaymentWebhookPayload, PaymentWebhookVerificationResult>? onHandleWebhook = null) : IPaymentGateway
{
    public PaymentProviderType Provider => provider;

    public Task<CreateCheckoutResult> CreateCheckoutAsync(
        PaymentGatewayContext context,
        CreateCheckoutRequest request,
        CancellationToken cancellationToken = default)
    {
        var result = onCreateCheckout is not null
            ? onCreateCheckout(request)
            : new CreateCheckoutResult($"ref_{request.OrderId:N}", $"https://checkout.test/{request.OrderId}");
        return Task.FromResult(result);
    }

    public Task<PaymentWebhookVerificationResult> HandleWebhookAsync(
        PaymentGatewayContext context,
        PaymentWebhookPayload payload,
        CancellationToken cancellationToken = default)
    {
        var result = onHandleWebhook is not null
            ? onHandleWebhook(payload)
            : new PaymentWebhookVerificationResult(true, false, null, null, null, null, null);
        return Task.FromResult(result);
    }
}

internal sealed class SpyNotificationDispatcher : INotificationDispatcher
{
    public List<(string WebhookUrl, string? SigningSecret, string EventType, object Payload)> Dispatched { get; } = [];

    public Task DispatchAsync(
        string webhookUrl,
        string? signingSecret,
        string eventType,
        object payload,
        CancellationToken cancellationToken = default)
    {
        Dispatched.Add((webhookUrl, signingSecret, eventType, payload));
        return Task.CompletedTask;
    }
}

internal sealed class QueuedAiAgentClient(params AgentModelResponse[] responses) : IAIAgentClient
{
    private readonly Queue<AgentModelResponse> _responses = new(responses);

    public List<AgentModelRequest> CapturedRequests { get; } = [];

    public Task<AgentModelResponse> GenerateAsync(
        AgentModelRequest request,
        CancellationToken cancellationToken = default)
    {
        CapturedRequests.Add(request);
        if (_responses.Count == 0)
            return Task.FromResult(new AgentModelResponse("Done.", [], "STOP"));
        return Task.FromResult(_responses.Dequeue());
    }
}

internal sealed class StubHttpMessageHandler(
    Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
{
    public int CallCount { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        CallCount++;
        return Task.FromResult(handler(request));
    }
}
