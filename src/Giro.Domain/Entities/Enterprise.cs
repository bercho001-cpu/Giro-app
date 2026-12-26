using Giro.Domain.Common;
using Giro.Domain.Enums;
using Giro.Domain.Events;

namespace Giro.Domain.Entities;

public sealed class Enterprise : Entity
{
    private readonly List<Offering> _offerings = [];
    private readonly List<EnterprisePaymentConfig> _paymentConfigs = [];

    private Enterprise() { }

    public Enterprise(
        string name,
        string slug,
        string defaultCurrency = "USD",
        string timezone = "UTC",
        PaymentProviderType defaultPaymentProvider = PaymentProviderType.Stripe,
        string? notificationWebhookUrl = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Enterprise name is required.", nameof(name));
        if (string.IsNullOrWhiteSpace(slug))
            throw new ArgumentException("Enterprise slug is required.", nameof(slug));

        Name = name.Trim();
        Slug = slug.Trim().ToLowerInvariant();
        DefaultCurrency = defaultCurrency.Trim().ToUpperInvariant();
        Timezone = string.IsNullOrWhiteSpace(timezone) ? "UTC" : timezone.Trim();
        DefaultPaymentProvider = defaultPaymentProvider;
        NotificationWebhookUrl = string.IsNullOrWhiteSpace(notificationWebhookUrl) ? null : notificationWebhookUrl.Trim();
        IsActive = true;

        RaiseDomainEvent(new EnterpriseCreatedEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, Id, Slug, Name));
    }

    public string Name { get; private set; } = string.Empty;
    public string Slug { get; private set; } = string.Empty;
    public string DefaultCurrency { get; private set; } = "USD";
    public string Timezone { get; private set; } = "UTC";
    public PaymentProviderType DefaultPaymentProvider { get; private set; }
    public string? NotificationWebhookUrl { get; private set; }
    public string? WebhookSigningSecretProtected { get; private set; }
    public bool IsActive { get; private set; }

    public AgentConfiguration? AgentConfiguration { get; private set; }
    public IReadOnlyCollection<Offering> Offerings => _offerings.AsReadOnly();
    public IReadOnlyCollection<EnterprisePaymentConfig> PaymentConfigs => _paymentConfigs.AsReadOnly();

    public void UpdateProfile(
        string name,
        string defaultCurrency,
        string timezone,
        PaymentProviderType defaultPaymentProvider,
        string? notificationWebhookUrl,
        string? webhookSigningSecretProtected = null)
    {
        Name = name.Trim();
        DefaultCurrency = defaultCurrency.Trim().ToUpperInvariant();
        Timezone = timezone.Trim();
        DefaultPaymentProvider = defaultPaymentProvider;
        NotificationWebhookUrl = string.IsNullOrWhiteSpace(notificationWebhookUrl) ? null : notificationWebhookUrl.Trim();
        if (webhookSigningSecretProtected is not null)
            WebhookSigningSecretProtected = webhookSigningSecretProtected;
        Touch();
    }

    public void SetAgentConfiguration(AgentConfiguration config)
    {
        AgentConfiguration = config;
        Touch();
        RaiseDomainEvent(new AgentConfiguredEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, Id, config.ModelName));
    }
}
