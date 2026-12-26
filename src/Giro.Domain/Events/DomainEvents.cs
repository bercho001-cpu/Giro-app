using Giro.Domain.Common;
using Giro.Domain.Enums;

namespace Giro.Domain.Events;

public sealed record EnterpriseCreatedEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid EnterpriseId,
    string Slug,
    string Name) : IDomainEvent
{
    public string RoutingKey => "enterprise.created";
}

public sealed record AgentConfiguredEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid EnterpriseId,
    string ModelName) : IDomainEvent
{
    public string RoutingKey => "enterprise.agent_configured";
}

public sealed record OfferingUpsertedEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid EnterpriseId,
    Guid OfferingId,
    OfferingType Type,
    string Name,
    decimal BasePrice,
    string Currency) : IDomainEvent
{
    public string RoutingKey => "offering.upserted";
}

public sealed record OrderCreatedEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid EnterpriseId,
    Guid OrderId,
    string CustomerEmail,
    decimal TotalAmount,
    string Currency,
    PaymentProviderType PaymentProvider) : IDomainEvent
{
    public string RoutingKey => "order.created";
}

public sealed record PaymentLinkGeneratedEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid EnterpriseId,
    Guid OrderId,
    Guid PaymentTransactionId,
    PaymentProviderType Provider,
    string CheckoutUrl) : IDomainEvent
{
    public string RoutingKey => "payment.link_generated";
}

public sealed record PaymentApprovedEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid EnterpriseId,
    Guid OrderId,
    Guid PaymentTransactionId,
    PaymentProviderType Provider,
    string ExternalTransactionId,
    decimal Amount,
    string Currency) : IDomainEvent
{
    public string RoutingKey => "payment.approved";
}

public sealed record PaymentFailedEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid EnterpriseId,
    Guid OrderId,
    Guid PaymentTransactionId,
    PaymentProviderType Provider,
    string Reason) : IDomainEvent
{
    public string RoutingKey => "payment.failed";
}

public sealed record BookingHeldEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid EnterpriseId,
    Guid OrderId,
    Guid BookingId,
    Guid OfferingId,
    Guid? ScheduleSlotId,
    DateTimeOffset StartAtUtc,
    DateTimeOffset EndAtUtc,
    int Quantity) : IDomainEvent
{
    public string RoutingKey => "booking.held";
}

public sealed record BookingConfirmedEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid EnterpriseId,
    Guid OrderId,
    Guid BookingId,
    Guid OfferingId,
    string CustomerName,
    string CustomerEmail,
    DateTimeOffset StartAtUtc,
    DateTimeOffset EndAtUtc) : IDomainEvent
{
    public string RoutingKey => "booking.confirmed";
}

public sealed record BookingCancelledEvent(
    Guid EventId,
    DateTimeOffset OccurredAtUtc,
    Guid EnterpriseId,
    Guid OrderId,
    Guid BookingId,
    Guid? ScheduleSlotId,
    int Quantity,
    string Reason) : IDomainEvent
{
    public string RoutingKey => "booking.cancelled";
}
