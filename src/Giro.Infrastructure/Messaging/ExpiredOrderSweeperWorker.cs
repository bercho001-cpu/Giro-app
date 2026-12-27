using Giro.Application.Features.Sales;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Giro.Infrastructure.Messaging;

public sealed class ExpiredOrderSweeperWorker(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    ILogger<ExpiredOrderSweeperWorker> logger) : BackgroundService
{
    private readonly TimeSpan _pollInterval = TimeSpan.FromSeconds(
        Math.Max(15, configuration.GetValue("Orders:ExpirationPollIntervalSeconds", 60)));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("ExpiredOrderSweeperWorker started (interval={IntervalSeconds}s)",
            _pollInterval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<ExpiredOrderService>();
                await service.ExpirePendingOrdersAsync(DateTimeOffset.UtcNow, batchSize: 50, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in ExpiredOrderSweeperWorker cycle; retrying next interval.");
            }

            await Task.Delay(_pollInterval, stoppingToken);
        }
    }
}
