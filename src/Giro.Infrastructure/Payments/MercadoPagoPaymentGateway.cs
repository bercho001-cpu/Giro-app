using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Giro.Application.Common.Interfaces;
using Giro.Application.Common.Models;
using Giro.Domain.Enums;

namespace Giro.Infrastructure.Payments;

public sealed class MercadoPagoPaymentGateway(HttpClient httpClient) : IPaymentGateway
{
    public PaymentProviderType Provider => PaymentProviderType.MercadoPago;

    public async Task<CreateCheckoutResult> CreateCheckoutAsync(
        PaymentGatewayContext context,
        CreateCheckoutRequest request,
        CancellationToken cancellationToken = default)
    {
        var accessToken = JsonHelper.GetRequiredString(context.DecryptedCredentialsJson, "accessToken");

        var body = new
        {
            items = request.Items.Select(item => new
            {
                title = item.Name,
                description = item.Description ?? item.Name,
                quantity = item.Quantity,
                currency_id = request.Currency.ToUpperInvariant(),
                unit_price = Math.Round(item.UnitPrice, 2)
            }).ToArray(),
            payer = new
            {
                name = request.CustomerName,
                email = request.CustomerEmail
            },
            external_reference = request.OrderId.ToString(),
            notification_url = request.NotificationUrl,
            back_urls = new
            {
                success = request.SuccessUrl,
                failure = request.CancelUrl,
                pending = request.SuccessUrl
            },
            auto_return = "approved"
        };

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, "https://api.mercadopago.com/checkout/preferences")
        {
            Content = JsonContent.Create(body)
        };
        httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await httpClient.SendAsync(httpReq, cancellationToken);
        var raw = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"MercadoPago returned HTTP {(int)response.StatusCode}: {raw}");

        using var doc = JsonDocument.Parse(raw);
        var preferenceId = doc.RootElement.GetProperty("id").GetString()!;
        var checkoutUrl = context.UseSandbox && doc.RootElement.TryGetProperty("sandbox_init_point", out var sb)
            ? sb.GetString()!
            : doc.RootElement.GetProperty("init_point").GetString()!;

        return new CreateCheckoutResult(preferenceId, checkoutUrl);
    }

    public async Task<PaymentWebhookVerificationResult> HandleWebhookAsync(
        PaymentGatewayContext context,
        PaymentWebhookPayload payload,
        CancellationToken cancellationToken = default)
    {
        string? paymentId = null;
        string? eventType = null;

        if (!string.IsNullOrWhiteSpace(payload.RawBody))
        {
            try
            {
                using var doc = JsonDocument.Parse(payload.RawBody);
                var root = doc.RootElement;
                if (root.TryGetProperty("type", out var t))
                    eventType = t.GetString();
                if (root.TryGetProperty("data", out var data) && data.TryGetProperty("id", out var idEl))
                    paymentId = idEl.ValueKind == JsonValueKind.Number ? idEl.GetRawText() : idEl.GetString();
            }
            catch (JsonException)
            {
                // MercadoPago IPN may send query-only notifications.
            }
        }

        paymentId ??= HeaderHelper.GetQuery(payload.QueryParameters, "data.id")
                   ?? HeaderHelper.GetQuery(payload.QueryParameters, "id");
        eventType ??= HeaderHelper.GetQuery(payload.QueryParameters, "type")
                   ?? HeaderHelper.GetQuery(payload.QueryParameters, "topic");

        if (!string.IsNullOrWhiteSpace(context.DecryptedWebhookSecret) && !string.IsNullOrWhiteSpace(paymentId))
        {
            var xSignature = HeaderHelper.Get(payload.Headers, "x-signature");
            var xRequestId = HeaderHelper.Get(payload.Headers, "x-request-id");
            if (!VerifySignature(paymentId, xRequestId, xSignature, context.DecryptedWebhookSecret))
            {
                return new PaymentWebhookVerificationResult(false, false, null, null, null, null, "Invalid MercadoPago x-signature.");
            }
        }

        if (string.IsNullOrWhiteSpace(paymentId) ||
            (!string.IsNullOrWhiteSpace(eventType) && !eventType.Contains("payment", StringComparison.OrdinalIgnoreCase)))
        {
            return new PaymentWebhookVerificationResult(true, false, null, null, null, null, null);
        }

        // Authoritative lookup against MercadoPago Payments API.
        var accessToken = JsonHelper.GetRequiredString(context.DecryptedCredentialsJson, "accessToken");
        using var getReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.mercadopago.com/v1/payments/{Uri.EscapeDataString(paymentId)}");
        getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await httpClient.SendAsync(getReq, cancellationToken);
        var raw = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"MercadoPago payment lookup failed ({(int)response.StatusCode}): {raw}");

        using var paymentDoc = JsonDocument.Parse(raw);
        var pRoot = paymentDoc.RootElement;
        var statusStr = pRoot.TryGetProperty("status", out var sEl) ? sEl.GetString() : null;
        var extRef = pRoot.TryGetProperty("external_reference", out var erEl) ? erEl.GetString() : null;
        Guid? orderId = Guid.TryParse(extRef, out var parsedOrder) ? parsedOrder : null;

        return statusStr switch
        {
            "approved" => new PaymentWebhookVerificationResult(true, true, PaymentStatus.Approved, orderId, null, paymentId, null),
            "rejected" or "cancelled" => new PaymentWebhookVerificationResult(true, true, PaymentStatus.Failed, orderId, null, paymentId, $"MercadoPago status: {statusStr}"),
            "refunded" or "charged_back" => new PaymentWebhookVerificationResult(true, true, PaymentStatus.Refunded, orderId, null, paymentId, null),
            _ => new PaymentWebhookVerificationResult(true, false, null, orderId, null, paymentId, null)
        };
    }

    public static bool VerifySignature(string dataId, string? xRequestId, string? xSignature, string secret)
    {
        if (string.IsNullOrWhiteSpace(xSignature))
            return false;

        string? ts = null;
        string? v1 = null;
        foreach (var part in xSignature.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length != 2) continue;
            if (kv[0] == "ts") ts = kv[1];
            else if (kv[0] == "v1") v1 = kv[1];
        }

        if (string.IsNullOrWhiteSpace(ts) || string.IsNullOrWhiteSpace(v1))
            return false;

        var manifest = $"id:{dataId};request-id:{xRequestId ?? string.Empty};ts:{ts};";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var computed = Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes(manifest)));

        return v1.Length == computed.Length &&
               CryptographicOperations.FixedTimeEquals(
                   Encoding.UTF8.GetBytes(computed),
                   Encoding.UTF8.GetBytes(v1.ToLowerInvariant()));
    }
}
