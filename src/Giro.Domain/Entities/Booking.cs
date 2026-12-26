using Giro.Domain.Common;
using Giro.Domain.Enums;
using Giro.Domain.Events;

namespace Giro.Domain.Entities;

public sealed class Booking : Entity
{
    private Booking() { }

    public Booking(
        Guid enterpriseId,
        Guid orderId,
        Guid offeringId,
        Guid? scheduleSlotId,
        string customerName,
        string customerEmail,
        DateTimeOffset startAtUtc,
        DateTimeOffset endAtUtc,
        int quantity,
        string? metadataJson = null)
    {
        if (endAtUtc <= startAtUtc)
            throw new ArgumentException("Booking end time must be after start time.", nameof(endAtUtc));
        if (quantity <= 0)
            throw new ArgumentOutOfRangeException(nameof(quantity));

        EnterpriseId = enterpriseId;
        OrderId = orderId;
        OfferingId = offeringId;
        ScheduleSlotId = scheduleSlotId;
        CustomerName = customerName.Trim();
        CustomerEmail = customerEmail.Trim().ToLowerInvariant();
        StartAtUtc = startAtUtc.ToUniversalTime();
        EndAtUtc = endAtUtc.ToUniversalTime();
        Quantity = quantity;
        MetadataJson = string.IsNullOrWhiteSpace(metadataJson) ? "{}" : metadataJson.Trim();
        Status = ScheduleStatus.Tentative;

        RaiseDomainEvent(new BookingHeldEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, EnterpriseId, OrderId, Id, OfferingId, ScheduleSlotId, StartAtUtc, EndAtUtc, Quantity));
    }

    public Guid EnterpriseId { get; private set; }
    public Guid OrderId { get; private set; }
    public Guid OfferingId { get; private set; }
    public Guid? ScheduleSlotId { get; private set; }
    public string CustomerName { get; private set; } = string.Empty;
    public string CustomerEmail { get; private set; } = string.Empty;
    public DateTimeOffset StartAtUtc { get; private set; }
    public DateTimeOffset EndAtUtc { get; private set; }
    public int Quantity { get; private set; }
    public ScheduleStatus Status { get; private set; }
    public string MetadataJson { get; private set; } = "{}";

    public void Confirm()
    {
        if (Status == ScheduleStatus.Confirmed)
            return;

        Status = ScheduleStatus.Confirmed;
        Touch();
        RaiseDomainEvent(new BookingConfirmedEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, EnterpriseId, OrderId, Id, OfferingId, CustomerName, CustomerEmail, StartAtUtc, EndAtUtc));
    }

    public void Cancel(string reason)
    {
        if (Status == ScheduleStatus.Cancelled)
            return;

        Status = ScheduleStatus.Cancelled;
        Touch();
        RaiseDomainEvent(new BookingCancelledEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, EnterpriseId, OrderId, Id, ScheduleSlotId, Quantity, reason));
    }
}
