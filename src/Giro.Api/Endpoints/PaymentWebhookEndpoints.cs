using System.Text;
using Giro.Application.Common.Models;
using Giro.Application.Features.Sales;
using Giro.Domain.Enums;

namespace Giro.Api.Endpoints;

public static class PaymentWebhookEndpoints
{
    public static IEndpointRouteBuilder MapPaymentWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/webhooks/{enterpriseSlug}").WithTags("Payment Webhooks");

        group.MapPost("/stripe", (string enterpriseSlug, HttpRequest req, PaymentWebhookService service, CancellationToken ct) =>
            HandleAsync(enterpriseSlug, PaymentProviderType.Stripe, req, service, ct))
            .WithSummary("Stripe webhook receiver — emits PaymentApproved/Failed event to RabbitMQ");

        group.MapPost("/mercadopago", (string enterpriseSlug, HttpRequest req, PaymentWebhookService service, CancellationToken ct) =>
            HandleAsync(enterpriseSlug, PaymentProviderType.MercadoPago, req, service, ct))
            .WithSummary("Mercado Pago webhook/IPN receiver — verifies payment and emits event to RabbitMQ");

        group.MapPost("/paypal", (string enterpriseSlug, HttpRequest req, PaymentWebhookService service, CancellationToken ct) =>
            HandleAsync(enterpriseSlug, PaymentProviderType.PayPal, req, service, ct))
            .WithSummary("PayPal webhook receiver — auto-captures approved orders and emits event to RabbitMQ");

        return app;
    }

    private static async Task<IResult> HandleAsync(
        string enterpriseSlug,
        PaymentProviderType provider,
        HttpRequest req,
        PaymentWebhookService service,
        CancellationToken ct)
    {
        using var reader = new StreamReader(req.Body, Encoding.UTF8);
        var rawBody = await reader.ReadToEndAsync(ct);

        var headers = req.Headers.ToDictionary(
            h => h.Key,
            h => h.Value.ToString(),
            StringComparer.OrdinalIgnoreCase);

        var query = req.Query.ToDictionary(
            q => q.Key,
            q => q.Value.ToString(),
            StringComparer.OrdinalIgnoreCase);

        var result = await service.ProcessWebhookAsync(
            enterpriseSlug,
            provider,
            new PaymentWebhookPayload(rawBody, headers, query),
            ct);

        return result.IsSuccess
            ? Results.Ok(new { received = true })
            : Results.BadRequest(new { error = result.Error });
    }
}
