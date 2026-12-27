using Giro.Api.Security;
using Giro.Application.Features.Offerings;
using Giro.Domain.Enums;

namespace Giro.Api.Endpoints;

public static class OfferingEndpoints
{
    public static IEndpointRouteBuilder MapOfferingEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/enterprises/{slug}/offerings").WithTags("Offerings & Schedule Slots");

        group.MapPost("/", async (string slug, CreateOfferingRequest request, OfferingService service, CancellationToken ct) =>
        {
            var result = await service.CreateAsync(slug, request, ct);
            return result.IsSuccess
                ? Results.Created($"/api/enterprises/{slug}/offerings/{result.Value!.Id}", result.Value)
                : Results.BadRequest(new { error = result.Error });
        })
        .RequireEnterprisePermission(EnterprisePermission.CatalogWrite)
        .WithSummary("Create a customizable product, trip, hotel room, service, or appointment");

        group.MapGet("/", async (string slug, OfferingType? type, bool? onlyActive, OfferingService service, CancellationToken ct) =>
        {
            var result = await service.ListAsync(slug, type, onlyActive ?? true, ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.NotFound(new { error = result.Error });
        })
        .WithSummary("List offerings for an enterprise");

        group.MapPut("/{offeringId:guid}", async (string slug, Guid offeringId, UpdateOfferingRequest request, OfferingService service, CancellationToken ct) =>
        {
            var result = await service.UpdateAsync(slug, offeringId, request, ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.BadRequest(new { error = result.Error });
        })
        .RequireEnterprisePermission(EnterprisePermission.CatalogWrite)
        .WithSummary("Update an offering's details, price, stock, or custom JSON attributes");

        group.MapPost("/{offeringId:guid}/slots", async (string slug, Guid offeringId, CreateScheduleSlotRequest request, OfferingService service, CancellationToken ct) =>
        {
            var result = await service.CreateSlotAsync(slug, offeringId, request, ct);
            return result.IsSuccess
                ? Results.Created($"/api/enterprises/{slug}/offerings/{offeringId}/slots/{result.Value!.Id}", result.Value)
                : Results.BadRequest(new { error = result.Error });
        })
        .RequireEnterprisePermission(EnterprisePermission.SlotsWrite)
        .WithSummary("Add a bookable schedule slot (for trips, hotels, appointments, services)");

        group.MapGet("/{offeringId:guid}/slots", async (string slug, Guid offeringId, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, OfferingService service, CancellationToken ct) =>
        {
            var result = await service.ListSlotsAsync(slug, offeringId, fromUtc, toUtc, ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.NotFound(new { error = result.Error });
        })
        .WithSummary("List available schedule slots for an offering");

        return app;
    }
}
