using Giro.Api.Security;
using Giro.Application.Common.Interfaces;
using Giro.Application.Features.Sales;
using Giro.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Giro.Api.Endpoints;

public sealed record DirectCreateOrderRequest(
    Guid OfferingId,
    int Quantity,
    string CustomerName,
    string CustomerEmail,
    string? CustomerPhone = null,
    Guid? ScheduleSlotId = null,
    DateTimeOffset? CustomStartAtUtc = null,
    DateTimeOffset? CustomEndAtUtc = null,
    PaymentProviderType? PreferredProvider = null,
    string? SelectedOptionsJson = null,
    string? Notes = null);

public static class OrderEndpoints
{
    public static IEndpointRouteBuilder MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api").WithTags("Orders & Bookings");

        group.MapPost("/enterprises/{slug}/orders", async (string slug, DirectCreateOrderRequest request, IGiroDbContext db, SalesWorkflowService sales, CancellationToken ct) =>
        {
            var normalized = slug.Trim().ToLowerInvariant();
            var enterprise = await db.Enterprises.AsNoTracking().FirstOrDefaultAsync(e => e.Slug == normalized, ct);
            if (enterprise is null)
                return Results.NotFound(new { error = $"Enterprise '{slug}' not found." });

            var result = await sales.CreateSaleAndCheckoutAsync(
                new CreateSaleAndCheckoutRequest(
                    enterprise.Id,
                    null,
                    request.OfferingId,
                    request.Quantity,
                    request.CustomerName,
                    request.CustomerEmail,
                    request.CustomerPhone,
                    request.ScheduleSlotId,
                    request.CustomStartAtUtc,
                    request.CustomEndAtUtc,
                    request.PreferredProvider,
                    request.SelectedOptionsJson,
                    request.Notes),
                ct);

            return result.IsSuccess
                ? Results.Created($"/api/orders/{result.Value!.OrderId}", result.Value)
                : Results.BadRequest(new { error = result.Error });
        })
        .WithSummary("Directly create a sale, reserve slot/stock, and generate a payment link");

        group.MapGet("/enterprises/{slug}/orders", async (string slug, OrderStatus? status, IGiroDbContext db, CancellationToken ct) =>
        {
            var normalized = slug.Trim().ToLowerInvariant();
            var enterprise = await db.Enterprises.AsNoTracking().FirstOrDefaultAsync(e => e.Slug == normalized, ct);
            if (enterprise is null)
                return Results.NotFound(new { error = $"Enterprise '{slug}' not found." });

            var query = db.SaleOrders
                .AsNoTracking()
                .Include(o => o.Items)
                .Include(o => o.Bookings)
                .Include(o => o.Payments)
                .Where(o => o.EnterpriseId == enterprise.Id);

            if (status.HasValue)
                query = query.Where(o => o.Status == status.Value);

            var orders = await query.OrderByDescending(o => o.CreatedAtUtc).Take(100).ToListAsync(ct);

            return Results.Ok(orders.Select(o => new
            {
                o.Id,
                o.Status,
                o.CustomerName,
                o.CustomerEmail,
                o.TotalAmount,
                o.Currency,
                o.PaymentProvider,
                o.CheckoutUrl,
                o.PaidAtUtc,
                o.CreatedAtUtc,
                items = o.Items.Select(i => new { i.OfferingId, i.OfferingName, i.Quantity, i.UnitPrice, i.LineTotal }),
                bookings = o.Bookings.Select(b => new { b.Id, b.OfferingId, b.Status, b.StartAtUtc, b.EndAtUtc, b.Quantity }),
                payments = o.Payments.Select(p => new { p.Id, p.Provider, p.Status, p.ExternalReferenceId, p.ExternalTransactionId, p.CompletedAtUtc })
            }));
        })
        .RequireEnterprisePermission(EnterprisePermission.OrdersRead)
        .WithSummary("Enterprise view: list completed/pending sales & scheduled bookings");

        group.MapGet("/enterprises/{slug}/bookings", async (string slug, ScheduleStatus? status, IGiroDbContext db, CancellationToken ct) =>
        {
            var normalized = slug.Trim().ToLowerInvariant();
            var enterprise = await db.Enterprises.AsNoTracking().FirstOrDefaultAsync(e => e.Slug == normalized, ct);
            if (enterprise is null)
                return Results.NotFound(new { error = $"Enterprise '{slug}' not found." });

            var query = db.Bookings.AsNoTracking().Where(b => b.EnterpriseId == enterprise.Id);
            if (status.HasValue)
                query = query.Where(b => b.Status == status.Value);

            var bookings = await query.OrderBy(b => b.StartAtUtc).Take(200).ToListAsync(ct);
            return Results.Ok(bookings);
        })
        .RequireEnterprisePermission(EnterprisePermission.OrdersRead)
        .WithSummary("Enterprise view: list scheduled bookings (trips, hotels, appointments)");

        group.MapGet("/orders/{orderId:guid}", async (Guid orderId, IGiroDbContext db, CancellationToken ct) =>
        {
            var order = await db.SaleOrders
                .AsNoTracking()
                .Include(o => o.Items)
                .Include(o => o.Bookings)
                .Include(o => o.Payments)
                .FirstOrDefaultAsync(o => o.Id == orderId, ct);

            return order is null
                ? Results.NotFound(new { error = "Order not found." })
                : Results.Ok(new
                {
                    order.Id,
                    order.Status,
                    order.CustomerName,
                    order.CustomerEmail,
                    order.TotalAmount,
                    order.Currency,
                    order.PaymentProvider,
                    order.CheckoutUrl,
                    order.PaidAtUtc,
                    items = order.Items.Select(i => new { i.OfferingId, i.OfferingName, i.Quantity, i.UnitPrice, i.LineTotal }),
                    bookings = order.Bookings.Select(b => new { b.Id, b.Status, b.StartAtUtc, b.EndAtUtc, b.Quantity }),
                    payments = order.Payments.Select(p => new { p.Id, p.Provider, p.Status, p.ExternalTransactionId, p.CompletedAtUtc })
                });
        })
        .WithSummary("Get order status (also default return URL after checkout)");

        return app;
    }
}
