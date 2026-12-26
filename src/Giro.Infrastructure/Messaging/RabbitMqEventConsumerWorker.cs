using System.Text;
using System.Text.Json;
using Giro.Application.Common.Interfaces;
using Giro.Domain.Entities;
using Giro.Domain.Events;
using Giro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Giro.Infrastructure.Messaging;

public sealed class RabbitMqEventConsumerWorker(
    IServiceScopeFactory scopeFactory,
    RabbitMqConnectionProvider connectionProvider,
    IOptions<RabbitMqOptions> options,
    ILogger<RabbitMqEventConsumerWorker> logger) : BackgroundService
{
    private readonly RabbitMqOptions _options = options.Value;

    private static readonly Dictionary<string, Type> EventTypes = new(StringComparer.Ordinal)
    {
        [typeof(OrderCreatedEvent).FullName!] = typeof(OrderCreatedEvent),
        [typeof(PaymentApprovedEvent).FullName!] = typeof(PaymentApprovedEvent),
        [typeof(PaymentFailedEvent).FullName!] = typeof(PaymentFailedEvent)
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var connection = await connectionProvider.GetConnectionAsync(stoppingToken);
                await using var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
                await RabbitMqTopology.DeclareAsync(channel, _options, stoppingToken);
                await channel.BasicQosAsync(0, 10, false, stoppingToken);

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (_, ea) =>
                {
                    await HandleDeliveryAsync(channel, ea, stoppingToken);
                };

                await channel.BasicConsumeAsync(
                    queue: _options.WorkerQueueName,
                    autoAck: false,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                logger.LogInformation("RabbitMqEventConsumerWorker subscribed to queue {Queue}", _options.WorkerQueueName);
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "RabbitMqEventConsumerWorker disconnected; reconnecting in 5s.");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private async Task HandleDeliveryAsync(IChannel channel, BasicDeliverEventArgs ea, CancellationToken ct)
    {
        var eventTypeName = ea.BasicProperties.Type;
        var eventIdStr = ea.BasicProperties.MessageId;
        var json = Encoding.UTF8.GetString(ea.Body.ToArray());

        try
        {
            if (string.IsNullOrWhiteSpace(eventTypeName) || !EventTypes.TryGetValue(eventTypeName, out var clrType))
            {
                // Event has no consumer handler (audit/telemetry event) — acknowledge safely.
                await channel.BasicAckAsync(ea.DeliveryTag, false, ct);
                return;
            }

            if (!Guid.TryParse(eventIdStr, out var eventId))
            {
                logger.LogWarning("Dropping event without valid MessageId: {Type}", eventTypeName);
                await channel.BasicAckAsync(ea.DeliveryTag, false, ct);
                return;
            }

            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<GiroDbContext>();

            // Idempotency guard so redelivered messages never double-confirm or double-notify.
            if (await db.ProcessedEvents.AnyAsync(p => p.EventId == eventId, ct))
            {
                await channel.BasicAckAsync(ea.DeliveryTag, false, ct);
                return;
            }

            var payload = JsonSerializer.Deserialize(json, clrType);
            if (payload is not null)
            {
                var handlerType = typeof(IIntegrationEventHandler<>).MakeGenericType(clrType);
                var handlers = scope.ServiceProvider.GetServices(handlerType);

                foreach (var handler in handlers)
                {
                    if (handler is null) continue;
                    var method = handlerType.GetMethod(nameof(IIntegrationEventHandler<object>.HandleAsync))!;
                    var task = (Task)method.Invoke(handler, [payload, ct])!;
                    await task;
                }
            }

            db.ProcessedEvents.Add(new ProcessedEvent
            {
                EventId = eventId,
                EventType = eventTypeName,
                ProcessedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(ct);

            await channel.BasicAckAsync(ea.DeliveryTag, false, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed processing RabbitMQ event {Type} (Id={EventId}); routing to DLQ.",
                eventTypeName, eventIdStr);
            await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, ct);
        }
    }
}
