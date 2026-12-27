using Giro.Domain.Common;
using Giro.Domain.Enums;
using Giro.Domain.Events;

namespace Giro.Domain.Entities;

public sealed class SaleOrder : Entity
{
    private readonly List<SaleOrderItem> _items = [];
    private readonly List<Booking> _bookings = [];
    private readonly List<PaymentTransaction> _payments = [];

    private SaleOrder() { }

    public SaleOrder(
        Guid enterpriseId,
        Guid? conversationId,
        string customerName,
        string customerEmail,
        string? customerPhone,
        string currency,
        PaymentProviderType paymentProvider,
        string? notes = null)
    {
        if (string.IsNullOrWhiteSpace(customerName))
            throw new ArgumentException("Customer name is required.", nameof(customerName));
        if (string.IsNullOrWhiteSpace(customerEmail))
            throw new ArgumentException("Customer email is required.", nameof(customerEmail));

        EnterpriseId = enterpriseId;
        ConversationId = conversationId;
        CustomerName = customerName.Trim();
        CustomerEmail = customerEmail.Trim().ToLowerInvariant();
        CustomerPhone = string.IsNullOrWhiteSpace(customerPhone) ? null : customerPhone.Trim();
        Currency = currency.Trim().ToUpperInvariant();
        PaymentProvider = paymentProvider;
        Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        Status = OrderStatus.Draft;
    }

    public Guid EnterpriseId { get; private set; }
    public Guid? ConversationId { get; private set; }
    public string CustomerName { get; private set; } = string.Empty;
    public string CustomerEmail { get; private set; } = string.Empty;
    public string? CustomerPhone { get; private set; }
    public string Currency { get; private set; } = "USD";
    public decimal TotalAmount { get; private set; }
    public OrderStatus Status { get; private set; }
    public PaymentProviderType PaymentProvider { get; private set; }
    public string? CheckoutUrl { get; private set; }
    public string? Notes { get; private set; }
    public DateTimeOffset? PaidAtUtc { get; private set; }
    public DateTimeOffset? ExpiresAtUtc { get; private set; }

    public IReadOnlyCollection<SaleOrderItem> Items => _items.AsReadOnly();
    public IReadOnlyCollection<Booking> Bookings => _bookings.AsReadOnly();
    public IReadOnlyCollection<PaymentTransaction> Payments => _payments.AsReadOnly();

    public SaleOrderItem AddItem(Guid offeringId, string offeringName, int quantity, decimal unitPrice, string? selectedOptionsJson = null)
    {
        if (quantity <= 0)
            throw new ArgumentOutOfRangeException(nameof(quantity));
        if (unitPrice < 0)
            throw new ArgumentOutOfRangeException(nameof(unitPrice));

        var item = new SaleOrderItem(Id, offeringId, offeringName, quantity, unitPrice, selectedOptionsJson);
        _items.Add(item);
        TotalAmount = _items.Sum(i => i.LineTotal);
        Touch();
        return item;
    }

    public void SubmitForPayment(TimeSpan? paymentWindow = null)
    {
        if (_items.Count == 0)
            throw new InvalidOperationException("Cannot submit an empty order for payment.");

        Status = OrderStatus.PendingPayment;
        ExpiresAtUtc = DateTimeOffset.UtcNow.Add(paymentWindow ?? TimeSpan.FromMinutes(30));
        Touch();
        RaiseDomainEvent(new OrderCreatedEvent(
            Guid.NewGuid(), DateTimeOffset.UtcNow, EnterpriseId, Id, CustomerEmail, TotalAmount, Currency, PaymentProvider));
    }

    public bool IsExpired(DateTimeOffset nowUtc) =>
        Status == OrderStatus.PendingPayment && ExpiresAtUtc.HasValue && ExpiresAtUtc.Value <= nowUtc;

    public void AttachCheckoutUrl(string checkoutUrl)
    {
        CheckoutUrl = checkoutUrl;
        Touch();
    }

    public void MarkPaid()
    {
        if (Status is OrderStatus.Paid or OrderStatus.Scheduled)
            return;

        Status = OrderStatus.Paid;
        PaidAtUtc = DateTimeOffset.UtcNow;
        ExpiresAtUtc = null;
        Touch();
    }

    public void MarkScheduled()
    {
        if (Status == OrderStatus.Scheduled)
            return;

        Status = OrderStatus.Scheduled;
        ExpiresAtUtc = null;
        Touch();
    }

    public void Cancel()
    {
        if (Status is OrderStatus.Paid or OrderStatus.Scheduled)
            throw new InvalidOperationException("Cannot cancel an already paid or scheduled order without refunding.");

        Status = OrderStatus.Cancelled;
        ExpiresAtUtc = null;
        Touch();
    }

    public void MarkRefunded()
    {
        Status = OrderStatus.Refunded;
        Touch();
    }
}

public sealed class SaleOrderItem : Entity
{
    private SaleOrderItem() { }

    public SaleOrderItem(Guid orderId, Guid offeringId, string offeringName, int quantity, decimal unitPrice, string? selectedOptionsJson)
    {
        OrderId = orderId;
        OfferingId = offeringId;
        OfferingName = offeringName.Trim();
        Quantity = quantity;
        UnitPrice = unitPrice;
        LineTotal = quantity * unitPrice;
        SelectedOptionsJson = string.IsNullOrWhiteSpace(selectedOptionsJson) ? "{}" : selectedOptionsJson.Trim();
    }

    public Guid OrderId { get; private set; }
    public Guid OfferingId { get; private set; }
    public string OfferingName { get; private set; } = string.Empty;
    public int Quantity { get; private set; }
    public decimal UnitPrice { get; private set; }
    public decimal LineTotal { get; private set; }
    public string SelectedOptionsJson { get; private set; } = "{}";
}
