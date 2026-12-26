using RabbitMQ.Client;

namespace Giro.Infrastructure.Messaging;

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";

    public string? Uri { get; set; }
    public string HostName { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string UserName { get; set; } = "giro";
    public string Password { get; set; } = "giro_dev_password";
    public string VirtualHost { get; set; } = "/";
    public string ExchangeName { get; set; } = "giro.events";
    public string DeadLetterExchangeName { get; set; } = "giro.dlx";
    public string WorkerQueueName { get; set; } = "giro.events.worker";
    public string DeadLetterQueueName { get; set; } = "giro.events.dlq";
    public int OutboxPollIntervalMs { get; set; } = 1500;
    public int OutboxBatchSize { get; set; } = 50;
}

public sealed class RabbitMqConnectionProvider(Microsoft.Extensions.Options.IOptions<RabbitMqOptions> options) : IAsyncDisposable
{
    private readonly RabbitMqOptions _options = options.Value;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IConnection? _connection;

    public async Task<IConnection> GetConnectionAsync(CancellationToken cancellationToken)
    {
        if (_connection is { IsOpen: true })
            return _connection;

        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (_connection is { IsOpen: true })
                return _connection;

            var factory = !string.IsNullOrWhiteSpace(_options.Uri)
                ? new ConnectionFactory
                {
                    Uri = new Uri(_options.Uri.Trim()),
                    AutomaticRecoveryEnabled = true,
                    RequestedHeartbeat = TimeSpan.FromSeconds(60)
                }
                : new ConnectionFactory
                {
                    HostName = _options.HostName,
                    Port = _options.Port,
                    UserName = _options.UserName,
                    Password = _options.Password,
                    VirtualHost = _options.VirtualHost,
                    AutomaticRecoveryEnabled = true,
                    RequestedHeartbeat = TimeSpan.FromSeconds(60)
                };

            _connection = await factory.CreateConnectionAsync(cancellationToken);
            return _connection;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
            _connection = null;
        }
        _lock.Dispose();
    }
}

public static class RabbitMqTopology
{
    public static async Task DeclareAsync(IChannel channel, RabbitMqOptions options, CancellationToken ct)
    {
        await channel.ExchangeDeclareAsync(options.DeadLetterExchangeName, ExchangeType.Fanout, durable: true, autoDelete: false, cancellationToken: ct);
        await channel.QueueDeclareAsync(options.DeadLetterQueueName, durable: true, exclusive: false, autoDelete: false, cancellationToken: ct);
        await channel.QueueBindAsync(options.DeadLetterQueueName, options.DeadLetterExchangeName, string.Empty, cancellationToken: ct);

        await channel.ExchangeDeclareAsync(options.ExchangeName, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: ct);

        var queueArgs = new Dictionary<string, object?>
        {
            ["x-dead-letter-exchange"] = options.DeadLetterExchangeName
        };

        await channel.QueueDeclareAsync(options.WorkerQueueName, durable: true, exclusive: false, autoDelete: false, arguments: queueArgs, cancellationToken: ct);
        await channel.QueueBindAsync(options.WorkerQueueName, options.ExchangeName, "#", cancellationToken: ct);
    }
}
