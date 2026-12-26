using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Giro.Application.Common.Interfaces;
using Giro.Application.Common.Models;
using Giro.Domain.Enums;

namespace Giro.Infrastructure.Payments;

public sealed class PayPalPaymentGateway(HttpClient httpClient) : IPaymentGateway
{
    public PaymentProviderType Provider => PaymentProviderType.PayPal;

    public async Task<CreateCheckoutResult> CreateCheckoutAsync(
        PaymentGatewayContext context,
        CreateCheckoutRequest request,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = GetBaseUrl(context.UseSandbox);
        var accessToken = await GetAccessTokenAsync(baseUrl, context.DecryptedCredentialsJson, cancellationToken);

        var body = new
        {
            intent = "CAPTURE",
            purchase_units = new[]
            {
                new
                {
                    reference_id = request.OrderId.ToString(),
                    custom_id = request.OrderId.ToString(),
                    description = request.Items.FirstOrDefault()?.Name ?? $"Order {request.OrderId}",
                    amount = new
                    {
                        currency_code = request.Currency.ToUpperInvariant(),
                        value = request.TotalAmount.ToString("F2", CultureInfo.InvariantCulture)
                    }
                }
            },
            application_context = new
            {
                return_url = request.SuccessUrl,
                cancel_url = request.CancelUrl,
                user_action = "PAY_NOW"
            }
        };

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v2/checkout/orders")
        {
            Content = JsonContent.Create(body)
        };
        httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await httpClient.SendAsync(httpReq, cancellationToken);
        var raw = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"PayPal returned HTTP {(int)response.StatusCode}: {raw}");

        using var doc = JsonDocument.Parse(raw);
        var paypalOrderId = doc.RootElement.GetProperty("id").GetString()!;
        string? approveUrl = null;

        if (doc.RootElement.TryGetProperty("links", out var links))
        {
            foreach (var link in links.EnumerateArray())
            {
                var rel = link.TryGetProperty("rel", out var relEl) ? relEl.GetString() : null;
                if (rel is "approve" or "payer-action")
                {
                    approveUrl = link.GetProperty("href").GetString();
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(approveUrl))
            throw new InvalidOperationException("PayPal did not return an approval URL.");

        return new CreateCheckoutResult(paypalOrderId, approveUrl);
    }

    public async Task<PaymentWebhookVerificationResult> HandleWebhookAsync(
        PaymentGatewayContext context,
        PaymentWebhookPayload payload,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = GetBaseUrl(context.UseSandbox);
        var accessToken = await GetAccessTokenAsync(baseUrl, context.DecryptedCredentialsJson, cancellationToken);

        using var doc = JsonDocument.Parse(payload.RawBody);
        var root = doc.RootElement;

        if (!string.IsNullOrWhiteSpace(context.ExternalWebhookId))
        {
            var isValid = await VerifyWebhookSignatureAsync(baseUrl, accessToken, context.ExternalWebhookId, payload.Headers, root, cancellationToken);
            if (!isValid)
                return new PaymentWebhookVerificationResult(false, false, null, null, null, null, "Invalid PayPal webhook signature.");
        }

        var eventType = root.TryGetProperty("event_type", out var et) ? et.GetString() : null;
        if (!root.TryGetProperty("resource", out var resource))
            return new PaymentWebhookVerificationResult(true, false, null, null, null, null, null);

        var resourceId = resource.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        Guid? orderId = null;

        if (resource.TryGetProperty("custom_id", out var cid) && Guid.TryParse(cid.GetString(), out var parsedCustom))
            orderId = parsedCustom;
        else if (resource.TryGetProperty("purchase_units", out var units) && units.GetArrayLength() > 0)
        {
            var u = units[0];
            if (u.TryGetProperty("custom_id", out var ucid) && Guid.TryParse(ucid.GetString(), out var parsedUcid))
                orderId = parsedUcid;
            else if (u.TryGetProperty("reference_id", out var rref) && Guid.TryParse(rref.GetString(), out var parsedRef))
                orderId = parsedRef;
        }

        if (eventType == "CHECKOUT.ORDER.APPROVED" && !string.IsNullOrWhiteSpace(resourceId))
        {
            // Automatically capture funds so the enterprise only needs to receive the payment.
            var captured = await TryCaptureOrderAsync(baseUrl, accessToken, resourceId, cancellationToken);
            return new PaymentWebhookVerificationResult(
                true, true,
                captured ? PaymentStatus.Approved : PaymentStatus.Failed,
                orderId, resourceId, resourceId,
                captured ? null : "PayPal order capture failed.");
        }

        return eventType switch
        {
            "PAYMENT.CAPTURE.COMPLETED" =>
                new PaymentWebhookVerificationResult(true, true, PaymentStatus.Approved, orderId, null, resourceId, null),
            "PAYMENT.CAPTURE.DENIED" or "PAYMENT.CAPTURE.DECLINED" =>
                new PaymentWebhookVerificationResult(true, true, PaymentStatus.Failed, orderId, null, resourceId, $"PayPal event: {eventType}"),
            "PAYMENT.CAPTURE.REFUNDED" =>
                new PaymentWebhookVerificationResult(true, true, PaymentStatus.Refunded, orderId, null, resourceId, null),
            _ => new PaymentWebhookVerificationResult(true, false, null, null, null, null, null)
        };
    }

    private async Task<string> GetAccessTokenAsync(string baseUrl, string credentialsJson, CancellationToken ct)
    {
        var clientId = JsonHelper.GetRequiredString(credentialsJson, "clientId");
        var clientSecret = JsonHelper.GetRequiredString(credentialsJson, "clientSecret");

        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/oauth2/token")
        {
            Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("grant_type", "client_credentials")])
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);

        using var response = await httpClient.SendAsync(req, ct);
        var raw = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"PayPal OAuth2 failed ({(int)response.StatusCode}): {raw}");

        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.GetProperty("access_token").GetString()!;
    }

    private async Task<bool> TryCaptureOrderAsync(string baseUrl, string accessToken, string paypalOrderId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v2/checkout/orders/{Uri.EscapeDataString(paypalOrderId)}/capture")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await httpClient.SendAsync(req, ct);
        if (!response.IsSuccessStatusCode)
            return false;

        var raw = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(raw);
        var status = doc.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;
        return string.Equals(status, "COMPLETED", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> VerifyWebhookSignatureAsync(
        string baseUrl,
        string accessToken,
        string webhookId,
        IReadOnlyDictionary<string, string> headers,
        JsonElement webhookEvent,
        CancellationToken ct)
    {
        var body = new
        {
            auth_algo = HeaderHelper.Get(headers, "PAYPAL-AUTH-ALGO"),
            cert_url = HeaderHelper.Get(headers, "PAYPAL-CERT-URL"),
            transmission_id = HeaderHelper.Get(headers, "PAYPAL-TRANSMISSION-ID"),
            transmission_sig = HeaderHelper.Get(headers, "PAYPAL-TRANSMISSION-SIG"),
            transmission_time = HeaderHelper.Get(headers, "PAYPAL-TRANSMISSION-TIME"),
            webhook_id = webhookId,
            webhook_event = webhookEvent
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/notifications/verify-webhook-signature")
        {
            Content = JsonContent.Create(body)
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await httpClient.SendAsync(req, ct);
        if (!response.IsSuccessStatusCode)
            return false;

        var raw = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(raw);
        var status = doc.RootElement.TryGetProperty("verification_status", out var s) ? s.GetString() : null;
        return string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetBaseUrl(bool useSandbox) =>
        useSandbox ? "https://api-m.sandbox.paypal.com" : "https://api-m.paypal.com";
}
