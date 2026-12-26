using Giro.Domain.Common;

namespace Giro.Domain.Entities;

public sealed class ScheduleSlot : Entity
{
    private ScheduleSlot() { }

    public ScheduleSlot(
        Guid enterpriseId,
        Guid offeringId,
        DateTimeOffset startAtUtc,
        DateTimeOffset endAtUtc,
        int capacity,
        decimal? priceOverride = null,
        string? label = null)
    {
        if (endAtUtc <= startAtUtc)
            throw new ArgumentException("End time must be after start time.", nameof(endAtUtc));
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be at least 1.");

        EnterpriseId = enterpriseId;
        OfferingId = offeringId;
        StartAtUtc = startAtUtc.ToUniversalTime();
        EndAtUtc = endAtUtc.ToUniversalTime();
        Capacity = capacity;
        ReservedCount = 0;
        PriceOverride = priceOverride;
        Label = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        IsActive = true;
    }

    public Guid EnterpriseId { get; private set; }
    public Guid OfferingId { get; private set; }
    public DateTimeOffset StartAtUtc { get; private set; }
    public DateTimeOffset EndAtUtc { get; private set; }
    public int Capacity { get; private set; }
    public int ReservedCount { get; private set; }
    public decimal? PriceOverride { get; private set; }
    public string? Label { get; private set; }
    public bool IsActive { get; private set; }

    public int AvailableCapacity => Math.Max(0, Capacity - ReservedCount);

    public bool CanReserve(int quantity) => IsActive && quantity > 0 && AvailableCapacity >= quantity;

    public void Reserve(int quantity)
    {
        if (!CanReserve(quantity))
            throw new InvalidOperationException($"Not enough capacity for slot '{Label ?? Id.ToString()}'. Available: {AvailableCapacity}, requested: {quantity}.");

        ReservedCount += quantity;
        Touch();
    }

    public void Release(int quantity)
    {
        if (quantity <= 0)
            return;
        ReservedCount = Math.Max(0, ReservedCount - quantity);
        Touch();
    }
}
