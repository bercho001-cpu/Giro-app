using Giro.Application.Common.Interfaces;
using Giro.Domain.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Giro.Application.EventHandlers;

public sealed class OrderCreatedEventHandler(ILogger<OrderCreatedEventHandler> logger)
    : IIntegrationEventHandler<OrderCreatedEvent>
{
    public Task HandleAsync(OrderCreatedEvent @event, CancellationToken cancellationToken = default)
    {
        logger.LogInformation(
            "Order created event received: OrderId={OrderId}, Enterprise={EnterpriseId}, Amount={Amount} {Currency}, Provider={Provider}",
            @event.OrderId, @event.EnterpriseId, @event.TotalAmount, @event.Currency, @event.PaymentProvider);
        return Task.CompletedTask;
    }
}

public sealed class PaymentApprovedEventHandler(
    IGiroDbContext db,
    INotificationDispatcher notificationDispatcher,
    ISecretProtector secretProtector,
    ILogger<PaymentApprovedEventHandler> logger)
    : IIntegrationEventHandler<PaymentApprovedEvent>
{
    public async Task HandleAsync(PaymentApprovedEvent @event, CancellationToken cancellationToken = default)
    {
        var order = await db.SaleOrders
            .Include(o => o.Bookings)
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == @event.OrderId, cancellationToken);

        if (order is null)
        {
            logger.LogWarning("PaymentApprovedEvent referenced missing order {OrderId}", @event.OrderId);
            return;
        }

        order.MarkPaid();

        foreach (var booking in order.Bookings)
        {
            booking.Confirm();
        }

        if (order.Bookings.Count > 0)
            order.MarkScheduled();

        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Order {OrderId} marked {Status} via {Provider} (Tx={ExternalTx}). Enterprise only receives payment!",
            order.Id, order.Status, @event.Provider, @event.ExternalTransactionId);

        // Notify the enterprise's configured webhook URL if present.
        var enterprise = await db.Enterprises
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == order.EnterpriseId, cancellationToken);

        if (!string.IsNullOrWhiteSpace(enterprise?.NotificationWebhookUrl))
        {
            var signingSecret = enterprise.WebhookSigningSecretProtected is null
                ? null
                : secretProtector.Unprotect(enterprise.WebhookSigningSecretProtected);

            await notificationDispatcher.DispatchAsync(
                enterprise.NotificationWebhookUrl,
                signingSecret,
                "sale.paid_and_scheduled",
                new
                {
                    enterpriseId = enterprise.Id,
                    enterpriseSlug = enterprise.Slug,
                    orderId = order.Id,
                    status = order.Status.ToString(),
                    customerName = order.CustomerName,
                    customerEmail = order.CustomerEmail,
                    totalAmount = order.TotalAmount,
                    currency = order.Currency,
                    provider = @event.Provider.ToString(),
                    externalTransactionId = @event.ExternalTransactionId,
                    paidAtUtc = order.PaidAtUtc,
                    items = order.Items.Select(i => new { i.OfferingId, i.OfferingName, i.Quantity, i.UnitPrice, i.LineTotal }),
                    bookings = order.Bookings.Select(b => new { b.Id, b.OfferingId, b.StartAtUtc, b.EndAtUtc, status = b.Status.ToString() })
                },
                cancellationToken);
        }
    }
}

public sealed class PaymentFailedEventHandler(
    IGiroDbContext db,
    ILogger<PaymentFailedEventHandler> logger)
    : IIntegrationEventHandler<PaymentFailedEvent>
{
    public async Task HandleAsync(PaymentFailedEvent @event, CancellationToken cancellationToken = default)
    {
        var order = await db.SaleOrders
            .Include(o => o.Bookings)
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == @event.OrderId, cancellationToken);

        if (order is null)
            return;

        if (order.Status is Domain.Enums.OrderStatus.Paid or Domain.Enums.OrderStatus.Scheduled)
            return;

        // Release held schedule slots.
        foreach (var booking in order.Bookings)
        {
            if (booking.ScheduleSlotId.HasValue)
            {
                var slot = await db.ScheduleSlots
                    .FirstOrDefaultAsync(s => s.Id == booking.ScheduleSlotId.Value, cancellationToken);
                slot?.Release(booking.Quantity);
            }

            booking.Cancel(@event.Reason);
        }

        // Release reserved product stock.
        foreach (var item in order.Items)
        {
            var offering = await db.Offerings
                .FirstOrDefaultAsync(o => o.Id == item.OfferingId, cancellationToken);
            offering?.ReleaseStock(item.Quantity);
        }

        order.Cancel();
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Order {OrderId} cancelled and held inventory/slots released. Reason: {Reason}",
            order.Id, @event.Reason);
    }
}
