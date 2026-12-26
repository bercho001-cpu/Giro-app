using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Giro.Application.Common.Interfaces;
using Giro.Application.Common.Models;
using Giro.Domain.Enums;

namespace Giro.Infrastructure.Payments;

public sealed class StripePaymentGateway(HttpClient httpClient) : IPaymentGateway
{
    public PaymentProviderType Provider => PaymentProviderType.Stripe;

    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BIF", "CLP", "DJF", "GNF", "JPY", "KMF", "KRW", "MGA", "PYG", "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF"
    };

    public async Task<CreateCheckoutResult> CreateCheckoutAsync(
        PaymentGatewayContext context,
        CreateCheckoutRequest request,
        CancellationToken cancellationToken = default)
    {
        var secretKey = JsonHelper.GetRequiredString(context.DecryptedCredentialsJson, "secretKey");

        var formFields = new List<KeyValuePair<string, string>>
        {
            new("mode", "payment"),
            new("client_reference_id", request.OrderId.ToString()),
            new("customer_email", request.CustomerEmail),
            new("success_url", request.SuccessUrl),
            new("cancel_url", request.CancelUrl),
            new("metadata[order_id]", request.OrderId.ToString()),
            new("metadata[enterprise_id]", context.EnterpriseId.ToString())
        };

        var currency = request.Currency.ToLowerInvariant();
        for (var i = 0; i < request.Items.Count; i++)
        {
            var item = request.Items[i];
            var unitAmount = ToMinorUnits(item.UnitPrice, currency);
            formFields.Add(new($"line_items[{i}][price_data][currency]", currency));
            formFields.Add(new($"line_items[{i}][price_data][unit_amount]", unitAmount.ToString()));
            formFields.Add(new($"line_items[{i}][price_data][product_data][name]", item.Name));
            if (!string.IsNullOrWhiteSpace(item.Description))
                formFields.Add(new($"line_items[{i}][price_data][product_data][description]", item.Description));
            formFields.Add(new($"line_items[{i}][quantity]", item.Quantity.ToString()));
        }

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, "https://api.stripe.com/v1/checkout/sessions")
        {
            Content = new FormUrlEncodedContent(formFields)
        };
        httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);

        using var response = await httpClient.SendAsync(httpReq, cancellationToken);
        var raw = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Stripe returned HTTP {(int)response.StatusCode}: {raw}");

        using var doc = JsonDocument.Parse(raw);
        var sessionId = doc.RootElement.GetProperty("id").GetString()!;
        var url = doc.RootElement.GetProperty("url").GetString()!;
        return new CreateCheckoutResult(sessionId, url);
    }

    public Task<PaymentWebhookVerificationResult> HandleWebhookAsync(
        PaymentGatewayContext context,
        PaymentWebhookPayload payload,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(context.DecryptedWebhookSecret))
        {
            var sigHeader = HeaderHelper.Get(payload.Headers, "Stripe-Signature");
            if (!VerifySignature(payload.RawBody, sigHeader, context.DecryptedWebhookSecret))
            {
                return Task.FromResult(new PaymentWebhookVerificationResult(
                    IsValid: false, ShouldProcess: false, Status: null, OrderId: null,
                    ExternalReferenceId: null, ExternalTransactionId: null, FailureReason: "Invalid Stripe signature."));
            }
        }

        using var doc = JsonDocument.Parse(payload.RawBody);
        var root = doc.RootElement;
        var eventType = root.TryGetProperty("type", out var t) ? t.GetString() : null;
        if (string.IsNullOrWhiteSpace(eventType) || !root.TryGetProperty("data", out var data) || !data.TryGetProperty("object", out var obj))
        {
            return Task.FromResult(new PaymentWebhookVerificationResult(true, false, null, null, null, null, null));
        }

        var sessionId = obj.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        var paymentIntentId = obj.TryGetProperty("payment_intent", out var piEl) ? piEl.GetString() : null;
        Guid? orderId = null;

        if (obj.TryGetProperty("client_reference_id", out var refEl) && Guid.TryParse(refEl.GetString(), out var parsedRef))
            orderId = parsedRef;
        else if (obj.TryGetProperty("metadata", out var meta) && meta.TryGetProperty("order_id", out var mid) && Guid.TryParse(mid.GetString(), out var parsedMeta))
            orderId = parsedMeta;

        return eventType switch
        {
            "checkout.session.completed" or "checkout.session.async_payment_succeeded" =>
                Task.FromResult(new PaymentWebhookVerificationResult(
                    true, true, PaymentStatus.Approved, orderId, sessionId, paymentIntentId ?? sessionId, null)),
            "checkout.session.expired" or "checkout.session.async_payment_failed" =>
                Task.FromResult(new PaymentWebhookVerificationResult(
                    true, true, PaymentStatus.Failed, orderId, sessionId, paymentIntentId, $"Stripe event: {eventType}")),
            "charge.refunded" =>
                Task.FromResult(new PaymentWebhookVerificationResult(
                    true, true, PaymentStatus.Refunded, orderId, sessionId, paymentIntentId, null)),
            _ => Task.FromResult(new PaymentWebhookVerificationResult(true, false, null, null, null, null, null))
        };
    }

    public static bool VerifySignature(string rawBody, string? signatureHeader, string webhookSecret)
    {
        if (string.IsNullOrWhiteSpace(signatureHeader))
            return false;

        string? timestamp = null;
        var signatures = new List<string>();

        foreach (var part in signatureHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length != 2) continue;
            if (kv[0] == "t") timestamp = kv[1];
            else if (kv[0] == "v1") signatures.Add(kv[1]);
        }

        if (string.IsNullOrWhiteSpace(timestamp) || signatures.Count == 0)
            return false;

        var signedPayload = $"{timestamp}.{rawBody}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(webhookSecret));
        var computed = Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes(signedPayload)));
        var computedBytes = Encoding.UTF8.GetBytes(computed);

        return signatures.Any(sig =>
            sig.Length == computed.Length &&
            CryptographicOperations.FixedTimeEquals(computedBytes, Encoding.UTF8.GetBytes(sig.ToLowerInvariant())));
    }

    private static long ToMinorUnits(decimal amount, string currency) =>
        ZeroDecimalCurrencies.Contains(currency)
            ? (long)Math.Round(amount, 0, MidpointRounding.AwayFromZero)
            : (long)Math.Round(amount * 100m, 0, MidpointRounding.AwayFromZero);
}
