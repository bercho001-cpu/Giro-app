namespace Giro.Domain.Enums;

public enum OrderStatus
{
    Draft = 0,
    PendingPayment = 1,
    Paid = 2,
    Scheduled = 3,
    Cancelled = 4,
    Refunded = 5
}
