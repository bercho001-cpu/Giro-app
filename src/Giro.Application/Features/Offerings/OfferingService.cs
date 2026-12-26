using System.Text.Json;
using Giro.Application.Common.Interfaces;
using Giro.Application.Common.Models;
using Giro.Domain.Entities;
using Giro.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Giro.Application.Features.Offerings;

public sealed record CreateOfferingRequest(
    OfferingType Type,
    string Sku,
    string Name,
    string Description,
    decimal BasePrice,
    string? Currency,
    bool RequiresScheduling,
    int? StockQuantity = null,
    JsonElement? CustomAttributes = null,
    string? ImageUrl = null);

public sealed record UpdateOfferingRequest(
    OfferingType Type,
    string Name,
    string Description,
    decimal BasePrice,
    string Currency,
    bool RequiresScheduling,
    int? StockQuantity,
    JsonElement? CustomAttributes,
    string? ImageUrl,
    bool IsActive);

public sealed record CreateScheduleSlotRequest(
    DateTimeOffset StartAtUtc,
    DateTimeOffset EndAtUtc,
    int Capacity,
    decimal? PriceOverride = null,
    string? Label = null);

public sealed record OfferingDto(
    Guid Id,
    OfferingType Type,
    string Sku,
    string Name,
    string Description,
    decimal BasePrice,
    string Currency,
    bool RequiresScheduling,
    int? StockQuantity,
    JsonElement CustomAttributes,
    string? ImageUrl,
    bool IsActive);

public sealed record ScheduleSlotDto(
    Guid Id,
    Guid OfferingId,
    DateTimeOffset StartAtUtc,
    DateTimeOffset EndAtUtc,
    int Capacity,
    int ReservedCount,
    int AvailableCapacity,
    decimal? PriceOverride,
    string? Label,
    bool IsActive);

public sealed class OfferingService(IGiroDbContext db)
{
    public async Task<Result<OfferingDto>> CreateAsync(string slug, CreateOfferingRequest request, CancellationToken ct)
    {
        var enterprise = await FindEnterpriseAsync(slug, ct);
        if (enterprise is null)
            return Result<OfferingDto>.Failure($"Enterprise '{slug}' not found.");

        var offering = new Offering(
            enterprise.Id,
            request.Type,
            request.Sku,
            request.Name,
            request.Description,
            request.BasePrice,
            string.IsNullOrWhiteSpace(request.Currency) ? enterprise.DefaultCurrency : request.Currency,
            request.RequiresScheduling,
            request.StockQuantity,
            request.CustomAttributes?.GetRawText(),
            request.ImageUrl);

        db.Offerings.Add(offering);
        await db.SaveChangesAsync(ct);

        return Result<OfferingDto>.Success(Map(offering));
    }

    public async Task<Result<IReadOnlyList<OfferingDto>>> ListAsync(string slug, OfferingType? type, bool onlyActive, CancellationToken ct)
    {
        var enterprise = await FindEnterpriseAsync(slug, ct);
        if (enterprise is null)
            return Result<IReadOnlyList<OfferingDto>>.Failure($"Enterprise '{slug}' not found.");

        var query = db.Offerings.Where(o => o.EnterpriseId == enterprise.Id);
        if (onlyActive)
            query = query.Where(o => o.IsActive);
        if (type.HasValue)
            query = query.Where(o => o.Type == type.Value);

        var items = await query.OrderBy(o => o.Name).ToListAsync(ct);
        return Result<IReadOnlyList<OfferingDto>>.Success(items.Select(Map).ToList());
    }

    public async Task<Result<OfferingDto>> UpdateAsync(string slug, Guid offeringId, UpdateOfferingRequest request, CancellationToken ct)
    {
        var enterprise = await FindEnterpriseAsync(slug, ct);
        if (enterprise is null)
            return Result<OfferingDto>.Failure($"Enterprise '{slug}' not found.");

        var offering = await db.Offerings
            .FirstOrDefaultAsync(o => o.Id == offeringId && o.EnterpriseId == enterprise.Id, ct);

        if (offering is null)
            return Result<OfferingDto>.Failure("Offering not found.");

        offering.Update(
            request.Type,
            request.Name,
            request.Description,
            request.BasePrice,
            request.Currency,
            request.RequiresScheduling,
            request.StockQuantity,
            request.CustomAttributes?.GetRawText(),
            request.ImageUrl,
            request.IsActive);

        await db.SaveChangesAsync(ct);
        return Result<OfferingDto>.Success(Map(offering));
    }

    public async Task<Result<ScheduleSlotDto>> CreateSlotAsync(string slug, Guid offeringId, CreateScheduleSlotRequest request, CancellationToken ct)
    {
        var enterprise = await FindEnterpriseAsync(slug, ct);
        if (enterprise is null)
            return Result<ScheduleSlotDto>.Failure($"Enterprise '{slug}' not found.");

        var offering = await db.Offerings
            .FirstOrDefaultAsync(o => o.Id == offeringId && o.EnterpriseId == enterprise.Id, ct);
        if (offering is null)
            return Result<ScheduleSlotDto>.Failure("Offering not found.");

        var slot = new ScheduleSlot(
            enterprise.Id,
            offering.Id,
            request.StartAtUtc,
            request.EndAtUtc,
            request.Capacity,
            request.PriceOverride,
            request.Label);

        db.ScheduleSlots.Add(slot);
        await db.SaveChangesAsync(ct);

        return Result<ScheduleSlotDto>.Success(MapSlot(slot));
    }

    public async Task<Result<IReadOnlyList<ScheduleSlotDto>>> ListSlotsAsync(
        string slug,
        Guid offeringId,
        DateTimeOffset? fromUtc,
        DateTimeOffset? toUtc,
        CancellationToken ct)
    {
        var enterprise = await FindEnterpriseAsync(slug, ct);
        if (enterprise is null)
            return Result<IReadOnlyList<ScheduleSlotDto>>.Failure($"Enterprise '{slug}' not found.");

        var query = db.ScheduleSlots
            .Where(s => s.EnterpriseId == enterprise.Id && s.OfferingId == offeringId && s.IsActive);

        if (fromUtc.HasValue)
            query = query.Where(s => s.EndAtUtc >= fromUtc.Value.ToUniversalTime());
        if (toUtc.HasValue)
            query = query.Where(s => s.StartAtUtc <= toUtc.Value.ToUniversalTime());

        var slots = await query.OrderBy(s => s.StartAtUtc).ToListAsync(ct);
        return Result<IReadOnlyList<ScheduleSlotDto>>.Success(slots.Select(MapSlot).ToList());
    }

    private Task<Enterprise?> FindEnterpriseAsync(string slug, CancellationToken ct)
    {
        var normalized = slug.Trim().ToLowerInvariant();
        return db.Enterprises.FirstOrDefaultAsync(e => e.Slug == normalized, ct);
    }

    private static OfferingDto Map(Offering o)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(o.CustomAttributesJson) ? "{}" : o.CustomAttributesJson);
        return new OfferingDto(
            o.Id, o.Type, o.Sku, o.Name, o.Description,
            o.BasePrice, o.Currency, o.RequiresScheduling,
            o.StockQuantity, doc.RootElement.Clone(), o.ImageUrl, o.IsActive);
    }

    private static ScheduleSlotDto MapSlot(ScheduleSlot s) => new(
        s.Id, s.OfferingId, s.StartAtUtc, s.EndAtUtc,
        s.Capacity, s.ReservedCount, s.AvailableCapacity,
        s.PriceOverride, s.Label, s.IsActive);
}
