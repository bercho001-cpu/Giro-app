using Giro.Application.Common.Interfaces;
using Giro.Application.Common.Models;
using Giro.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Giro.Application.Features.Sales;

public sealed class PaymentWebhookService(
    IGiroDbContext db,
    IPaymentGatewayResolver gatewayResolver,
    ISecretProtector secretProtector,
    ILogger<PaymentWebhookService> logger)
{
    public async Task<Result> ProcessWebhookAsync(
        string enterpriseSlug,
        PaymentProviderType provider,
        PaymentWebhookPayload payload,
        CancellationToken ct)
    {
        var normalizedSlug = enterpriseSlug.Trim().ToLowerInvariant();
        var enterprise = await db.Enterprises
            .Include(e => e.PaymentConfigs)
            .FirstOrDefaultAsync(e => e.Slug == normalizedSlug, ct);

        if (enterprise is null)
            return Result.Failure($"Enterprise '{enterpriseSlug}' not found.");

        var config = enterprise.PaymentConfigs.FirstOrDefault(p => p.Provider == provider && p.IsEnabled);
        if (config is null)
            return Result.Failure($"Payment provider '{provider}' is not configured for '{enterpriseSlug}'.");

        var context = new PaymentGatewayContext(
            enterprise.Id,
            enterprise.Slug,
            provider,
            config.UseSandbox,
            secretProtector.Unprotect(config.ProtectedCredentialsJson),
            config.ProtectedWebhookSecret is null ? null : secretProtector.Unprotect(config.ProtectedWebhookSecret),
            config.ExternalWebhookId);

        var gateway = gatewayResolver.Resolve(provider);
        var verification = await gateway.HandleWebhookAsync(context, payload, ct);

        if (!verification.IsValid)
        {
            logger.LogWarning("Invalid {Provider} webhook for enterprise {Slug}: {Reason}",
                provider, enterpriseSlug, verification.FailureReason);
            return Result.Failure(verification.FailureReason ?? "Invalid webhook signature.");
        }

        if (!verification.ShouldProcess || !verification.Status.HasValue)
            return Result.Success();

        // Locate matching transaction by OrderId or ExternalReferenceId.
        var transaction = await db.PaymentTransactions
            .FirstOrDefaultAsync(t =>
                t.EnterpriseId == enterprise.Id &&
                t.Provider == provider &&
                ((verification.OrderId.HasValue && t.OrderId == verification.OrderId.Value) ||
                 (verification.ExternalReferenceId != null && t.ExternalReferenceId == verification.ExternalReferenceId)), ct);

        if (transaction is null)
        {
            logger.LogWarning("No payment transaction matched webhook for enterprise {Slug}, orderId={OrderId}, ref={Ref}",
                enterpriseSlug, verification.OrderId, verification.ExternalReferenceId);
            return Result.Success();
        }

        switch (verification.Status.Value)
        {
            case PaymentStatus.Approved:
                transaction.MarkApproved(verification.ExternalTransactionId ?? transaction.ExternalReferenceId);
                break;
            case PaymentStatus.Failed:
                transaction.MarkFailed(verification.FailureReason ?? "Payment declined or expired.");
                break;
            case PaymentStatus.Refunded:
                transaction.MarkRefunded();
                break;
        }

        // Domain event (PaymentApprovedEvent / PaymentFailedEvent) is written atomically into OutboxMessages
        // and processed asynchronously by RabbitMQ workers.
        await db.SaveChangesAsync(ct);
        return Result.Success();
    }
}
