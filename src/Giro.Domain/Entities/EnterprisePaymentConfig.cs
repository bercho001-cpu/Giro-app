using Giro.Domain.Common;
using Giro.Domain.Enums;

namespace Giro.Domain.Entities;

public sealed class EnterprisePaymentConfig : Entity
{
    private EnterprisePaymentConfig() { }

    public EnterprisePaymentConfig(
        Guid enterpriseId,
        PaymentProviderType provider,
        bool isEnabled,
        bool useSandbox,
        string protectedCredentialsJson,
        string? protectedWebhookSecret = null,
        string? externalWebhookId = null)
    {
        EnterpriseId = enterpriseId;
        Provider = provider;
        IsEnabled = isEnabled;
        UseSandbox = useSandbox;
        ProtectedCredentialsJson = protectedCredentialsJson;
        ProtectedWebhookSecret = protectedWebhookSecret;
        ExternalWebhookId = externalWebhookId;
    }

    public Guid EnterpriseId { get; private set; }
    public PaymentProviderType Provider { get; private set; }
    public bool IsEnabled { get; private set; }
    public bool UseSandbox { get; private set; } = true;

    /// <summary>
    /// Encrypted JSON containing provider credentials:
    /// Stripe: { "secretKey": "sk_test_..." }
    /// MercadoPago: { "accessToken": "TEST-..." }
    /// PayPal: { "clientId": "...", "clientSecret": "..." }
    /// </summary>
    public string ProtectedCredentialsJson { get; private set; } = string.Empty;

    /// <summary>Encrypted webhook signing secret (Stripe whsec_..., MercadoPago secret).</summary>
    public string? ProtectedWebhookSecret { get; private set; }

    /// <summary>Provider-side webhook identifier (e.g. PayPal WebhookId).</summary>
    public string? ExternalWebhookId { get; private set; }

    public void Update(
        bool isEnabled,
        bool useSandbox,
        string protectedCredentialsJson,
        string? protectedWebhookSecret,
        string? externalWebhookId)
    {
        IsEnabled = isEnabled;
        UseSandbox = useSandbox;
        ProtectedCredentialsJson = protectedCredentialsJson;
        ProtectedWebhookSecret = protectedWebhookSecret;
        ExternalWebhookId = externalWebhookId;
        Touch();
    }
}
