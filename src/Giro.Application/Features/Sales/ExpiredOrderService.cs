using Giro.Application.Common.Interfaces;
using Giro.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Giro.Application.Features.Sales;

public sealed class ExpiredOrderService(
    IGiroDbContext db,
    ILogger<ExpiredOrderService> logger)
{
    public async Task<int> ExpirePendingOrdersAsync(
        DateTimeOffset nowUtc,
        int batchSize = 50,
        CancellationToken cancellationToken = default)
    {
        var expiredOrders = await db.SaleOrders
            .Include(o => o.Bookings)
            .Include(o => o.Items)
            .Where(o => o.Status == OrderStatus.PendingPayment
                        && o.ExpiresAtUtc != null
                        && o.ExpiresAtUtc <= nowUtc)
            .OrderBy(o => o.ExpiresAtUtc)
            .Take(batchSize)
            .ToListAsync(cancellationToken);

        if (expiredOrders.Count == 0)
            return 0;

        foreach (var order in expiredOrders)
        {
            foreach (var booking in order.Bookings)
            {
                if (booking.ScheduleSlotId.HasValue)
                {
                    var slot = await db.ScheduleSlots
                        .FirstOrDefaultAsync(s => s.Id == booking.ScheduleSlotId.Value, cancellationToken);
                    slot?.Release(booking.Quantity);
                }

                booking.Cancel("Payment checkout expired.");
            }

            foreach (var item in order.Items)
            {
                var offering = await db.Offerings
                    .FirstOrDefaultAsync(o => o.Id == item.OfferingId, cancellationToken);
                offering?.ReleaseStock(item.Quantity);
            }

            order.Cancel();
        }

        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Expired {Count} abandoned pending-payment order(s) and released held slots/stock.",
            expiredOrders.Count);

        return expiredOrders.Count;
    }
}
