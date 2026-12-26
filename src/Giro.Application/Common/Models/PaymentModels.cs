using Giro.Domain.Enums;

namespace Giro.Application.Common.Models;

public sealed record StripeCredentials(string SecretKey);
public sealed record MercadoPagoCredentials(string AccessToken);
public sealed record PayPalCredentials(string ClientId, string ClientSecret);

public sealed record PaymentGatewayContext(
    Guid EnterpriseId,
    string EnterpriseSlug,
    PaymentProviderType Provider,
    bool UseSandbox,
    string DecryptedCredentialsJson,
    string? DecryptedWebhookSecret,
    string? ExternalWebhookId);

public sealed record CreateCheckoutItem(
    string Name,
    string? Description,
    int Quantity,
    decimal UnitPrice);

public sealed record CreateCheckoutRequest(
    Guid OrderId,
    string CustomerName,
    string CustomerEmail,
    string Currency,
    decimal TotalAmount,
    IReadOnlyList<CreateCheckoutItem> Items,
    string SuccessUrl,
    string CancelUrl,
    string NotificationUrl);

public sealed record CreateCheckoutResult(
    string ExternalReferenceId,
    string CheckoutUrl);

public sealed record PaymentWebhookPayload(
    string RawBody,
    IReadOnlyDictionary<string, string> Headers,
    IReadOnlyDictionary<string, string> QueryParameters);

public sealed record PaymentWebhookVerificationResult(
    bool IsValid,
    bool ShouldProcess,
    PaymentStatus? Status,
    Guid? OrderId,
    string? ExternalReferenceId,
    string? ExternalTransactionId,
    string? FailureReason);
