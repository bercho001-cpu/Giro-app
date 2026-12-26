using Giro.Domain.Common;
using Giro.Domain.Enums;
using Giro.Domain.Events;

namespace Giro.Domain.Entities;

public sealed class PaymentTransaction : Entity
{
    private PaymentTransaction() { }

    public PaymentTransaction(
        Guid enterpriseId,
        Guid orderId,
        PaymentProviderType provider,
        decimal amount,
        string currency,
        string externalReferenceId,
        string checkoutUrl)
    {
        EnterpriseId = enterpriseId;
        OrderId = orderId;
        Provider = provider;
        Amount = amount;
        Currency = currency.Trim().ToUpperInvariant();
        ExternalReferenceId = externalReferenceId;
        CheckoutUrl = checkoutUrl;
        Status = PaymentStatus.Pending;

        RaiseDomainEvent(new PaymentLinkGeneratedEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, EnterpriseId, OrderId, Id, Provider, CheckoutUrl));
    }

    public Guid EnterpriseId { get; private set; }
    public Guid OrderId { get; private set; }
    public PaymentProviderType Provider { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; } = "USD";
    public PaymentStatus Status { get; private set; }
    public string ExternalReferenceId { get; private set; } = string.Empty;
    public string? ExternalTransactionId { get; private set; }
    public string CheckoutUrl { get; private set; } = string.Empty;
    public string? FailureReason { get; private set; }
    public DateTimeOffset? CompletedAtUtc { get; private set; }

    public void MarkApproved(string externalTransactionId)
    {
        if (Status == PaymentStatus.Approved)
            return;

        Status = PaymentStatus.Approved;
        ExternalTransactionId = externalTransactionId;
        CompletedAtUtc = DateTimeOffset.UtcNow;
        Touch();

        RaiseDomainEvent(new PaymentApprovedEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, EnterpriseId, OrderId, Id, Provider, externalTransactionId, Amount, Currency));
    }

    public void MarkFailed(string reason)
    {
        if (Status == PaymentStatus.Approved)
            return;
        if (Status == PaymentStatus.Failed)
            return;

        Status = PaymentStatus.Failed;
        FailureReason = reason;
        CompletedAtUtc = DateTimeOffset.UtcNow;
        Touch();

        RaiseDomainEvent(new PaymentFailedEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, EnterpriseId, OrderId, Id, Provider, reason));
    }

    public void MarkRefunded()
    {
        Status = PaymentStatus.Refunded;
        CompletedAtUtc = DateTimeOffset.UtcNow;
        Touch();
    }
}
