using System.Text;
using Giro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Giro.Infrastructure.Messaging;

public sealed class OutboxPublisherWorker(
    IServiceScopeFactory scopeFactory,
    RabbitMqConnectionProvider connectionProvider,
    IOptions<RabbitMqOptions> options,
    ILogger<OutboxPublisherWorker> logger) : BackgroundService
{
    private readonly RabbitMqOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("OutboxPublisherWorker started (exchange={Exchange})", _options.ExchangeName);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PublishPendingBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in OutboxPublisherWorker cycle; retrying shortly.");
            }

            await Task.Delay(_options.OutboxPollIntervalMs, stoppingToken);
        }
    }

    private async Task PublishPendingBatchAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<GiroDbContext>();

        var now = DateTimeOffset.UtcNow;
        var messages = await db.OutboxMessages
            .Where(m => m.ProcessedAtUtc == null
                        && m.RetryCount < 10
                        && (m.NextAttemptAtUtc == null || m.NextAttemptAtUtc <= now))
            .OrderBy(m => m.OccurredAtUtc)
            .Take(_options.OutboxBatchSize)
            .ToListAsync(ct);

        if (messages.Count == 0)
            return;

        var connection = await connectionProvider.GetConnectionAsync(ct);
        var channelOptions = new CreateChannelOptions(
            publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: true);

        await using var channel = await connection.CreateChannelAsync(channelOptions, ct);
        await RabbitMqTopology.DeclareAsync(channel, _options, ct);

        foreach (var message in messages)
        {
            try
            {
                var body = Encoding.UTF8.GetBytes(message.PayloadJson);
                var props = new BasicProperties
                {
                    MessageId = message.Id.ToString(),
                    Type = message.EventType,
                    ContentType = "application/json",
                    Persistent = true,
                    Timestamp = new AmqpTimestamp(message.OccurredAtUtc.ToUnixTimeSeconds())
                };

                await channel.BasicPublishAsync(
                    exchange: _options.ExchangeName,
                    routingKey: message.RoutingKey,
                    mandatory: false,
                    basicProperties: props,
                    body: body,
                    cancellationToken: ct);

                message.ProcessedAtUtc = DateTimeOffset.UtcNow;
                message.NextAttemptAtUtc = null;
                message.Error = null;
            }
            catch (Exception ex)
            {
                message.RetryCount++;
                var backoff = CalculateBackoff(message.RetryCount);
                message.NextAttemptAtUtc = DateTimeOffset.UtcNow.Add(backoff);
                message.Error = ex.Message.Length > 1900 ? ex.Message[..1900] : ex.Message;
                logger.LogWarning(ex, "Failed to publish outbox message {MessageId} (attempt {Attempt}, next retry in {BackoffSeconds}s)",
                    message.Id, message.RetryCount, backoff.TotalSeconds);
            }
        }

        await db.SaveChangesAsync(ct);
    }

    public static TimeSpan CalculateBackoff(int retryCount)
    {
        var exponent = Math.Clamp(retryCount, 1, 10);
        var seconds = Math.Min(300, Math.Pow(2, exponent) * 5);
        return TimeSpan.FromSeconds(seconds);
    }
}
