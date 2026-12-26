using Giro.Domain.Common;
using Giro.Domain.Enums;
using Giro.Domain.Events;

namespace Giro.Domain.Entities;

public sealed class Offering : Entity
{
    private readonly List<ScheduleSlot> _scheduleSlots = [];

    private Offering() { }

    public Offering(
        Guid enterpriseId,
        OfferingType type,
        string sku,
        string name,
        string description,
        decimal basePrice,
        string currency,
        bool requiresScheduling,
        int? stockQuantity = null,
        string? customAttributesJson = null,
        string? imageUrl = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Offering name is required.", nameof(name));
        if (basePrice < 0)
            throw new ArgumentOutOfRangeException(nameof(basePrice), "Base price cannot be negative.");

        EnterpriseId = enterpriseId;
        Type = type;
        Sku = string.IsNullOrWhiteSpace(sku) ? $"SKU-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}" : sku.Trim().ToUpperInvariant();
        Name = name.Trim();
        Description = description.Trim();
        BasePrice = basePrice;
        Currency = currency.Trim().ToUpperInvariant();
        RequiresScheduling = requiresScheduling;
        StockQuantity = stockQuantity;
        CustomAttributesJson = string.IsNullOrWhiteSpace(customAttributesJson) ? "{}" : customAttributesJson.Trim();
        ImageUrl = string.IsNullOrWhiteSpace(imageUrl) ? null : imageUrl.Trim();
        IsActive = true;

        RaiseDomainEvent(new OfferingUpsertedEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, EnterpriseId, Id, Type, Name, BasePrice, Currency));
    }

    public Guid EnterpriseId { get; private set; }
    public OfferingType Type { get; private set; }
    public string Sku { get; private set; } = string.Empty;
    public string Name { get; private set; } = string.Empty;
    public string Description { get; private set; } = string.Empty;
    public decimal BasePrice { get; private set; }
    public string Currency { get; private set; } = "USD";
    public bool RequiresScheduling { get; private set; }
    public int? StockQuantity { get; private set; }

    /// <summary>
    /// Enterprise-defined JSONB metadata (e.g., hotel room type, check-in/out policy,
    /// trip itinerary, baggage allowance, product variants, cancellation window).
    /// </summary>
    public string CustomAttributesJson { get; private set; } = "{}";
    public string? ImageUrl { get; private set; }
    public bool IsActive { get; private set; }

    public IReadOnlyCollection<ScheduleSlot> ScheduleSlots => _scheduleSlots.AsReadOnly();

    public void Update(
        OfferingType type,
        string name,
        string description,
        decimal basePrice,
        string currency,
        bool requiresScheduling,
        int? stockQuantity,
        string? customAttributesJson,
        string? imageUrl,
        bool isActive)
    {
        if (basePrice < 0)
            throw new ArgumentOutOfRangeException(nameof(basePrice), "Base price cannot be negative.");

        Type = type;
        Name = name.Trim();
        Description = description.Trim();
        BasePrice = basePrice;
        Currency = currency.Trim().ToUpperInvariant();
        RequiresScheduling = requiresScheduling;
        StockQuantity = stockQuantity;
        CustomAttributesJson = string.IsNullOrWhiteSpace(customAttributesJson) ? "{}" : customAttributesJson.Trim();
        ImageUrl = string.IsNullOrWhiteSpace(imageUrl) ? null : imageUrl.Trim();
        IsActive = isActive;
        Touch();

        RaiseDomainEvent(new OfferingUpsertedEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, EnterpriseId, Id, Type, Name, BasePrice, Currency));
    }

    public bool HasSufficientStock(int quantity) => StockQuantity is null || StockQuantity.Value >= quantity;

    public void ReserveStock(int quantity)
    {
        if (quantity <= 0)
            throw new ArgumentOutOfRangeException(nameof(quantity));
        if (StockQuantity is null)
            return;
        if (StockQuantity.Value < quantity)
            throw new InvalidOperationException($"Insufficient stock for offering '{Name}'. Available: {StockQuantity.Value}, requested: {quantity}.");

        StockQuantity -= quantity;
        Touch();
    }

    public void ReleaseStock(int quantity)
    {
        if (quantity <= 0 || StockQuantity is null)
            return;
        StockQuantity += quantity;
        Touch();
    }
}
