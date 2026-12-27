using Giro.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Giro.Application.Common.Interfaces;

public interface IGiroDbContext
{
    DbSet<Enterprise> Enterprises { get; }
    DbSet<AgentConfiguration> AgentConfigurations { get; }
    DbSet<EnterprisePaymentConfig> EnterprisePaymentConfigs { get; }
    DbSet<Offering> Offerings { get; }
    DbSet<ScheduleSlot> ScheduleSlots { get; }
    DbSet<Conversation> Conversations { get; }
    DbSet<ConversationMessage> ConversationMessages { get; }
    DbSet<SaleOrder> SaleOrders { get; }
    DbSet<SaleOrderItem> SaleOrderItems { get; }
    DbSet<Booking> Bookings { get; }
    DbSet<PaymentTransaction> PaymentTransactions { get; }
    DbSet<OutboxMessage> OutboxMessages { get; }
    DbSet<ProcessedEvent> ProcessedEvents { get; }
    DbSet<AppUser> AppUsers { get; }
    DbSet<EnterpriseMembership> EnterpriseMemberships { get; }
    DbSet<EnterpriseInvitation> EnterpriseInvitations { get; }
    DbSet<EnterpriseVerification> EnterpriseVerifications { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}

public interface IIntegrationEventHandler<in TEvent>
{
    Task HandleAsync(TEvent @event, CancellationToken cancellationToken = default);
}

public interface IAIAgentClient
{
    Task<Giro.Application.Common.Models.AgentModelResponse> GenerateAsync(
        Giro.Application.Common.Models.AgentModelRequest request,
        CancellationToken cancellationToken = default);
}

public interface IPaymentGateway
{
    Giro.Domain.Enums.PaymentProviderType Provider { get; }

    Task<Giro.Application.Common.Models.CreateCheckoutResult> CreateCheckoutAsync(
        Giro.Application.Common.Models.PaymentGatewayContext context,
        Giro.Application.Common.Models.CreateCheckoutRequest request,
        CancellationToken cancellationToken = default);

    Task<Giro.Application.Common.Models.PaymentWebhookVerificationResult> HandleWebhookAsync(
        Giro.Application.Common.Models.PaymentGatewayContext context,
        Giro.Application.Common.Models.PaymentWebhookPayload payload,
        CancellationToken cancellationToken = default);
}

public interface IPaymentGatewayResolver
{
    IPaymentGateway Resolve(Giro.Domain.Enums.PaymentProviderType provider);
}

public interface ISecretProtector
{
    string Protect(string plaintext);
    string Unprotect(string ciphertext);
}

public interface INotificationDispatcher
{
    Task DispatchAsync(
        string webhookUrl,
        string? signingSecret,
        string eventType,
        object payload,
        CancellationToken cancellationToken = default);
}

public interface IPublicUrlProvider
{
    string BaseUrl { get; }
}
