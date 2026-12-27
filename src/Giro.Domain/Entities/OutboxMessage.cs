namespace Giro.Domain.Entities;

/// <summary>
/// Transactional outbox record persisted atomically with domain state changes
/// and published asynchronously to RabbitMQ by OutboxPublisherWorker.
/// </summary>
public sealed class OutboxMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string EventType { get; set; } = string.Empty;
    public string RoutingKey { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = string.Empty;
    public DateTimeOffset OccurredAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ProcessedAtUtc { get; set; }
    public DateTimeOffset? NextAttemptAtUtc { get; set; }
    public int RetryCount { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// Tracks processed integration events for idempotent RabbitMQ consumption.
/// </summary>
public sealed class ProcessedEvent
{
    public Guid EventId { get; set; }
    public string EventType { get; set; } = string.Empty;
    public DateTimeOffset ProcessedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
