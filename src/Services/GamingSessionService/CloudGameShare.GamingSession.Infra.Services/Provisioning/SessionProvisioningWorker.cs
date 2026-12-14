using CloudGameShare.GamingSession.Domain.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CloudGameShare.GamingSession.Infra.Services.Provisioning;

internal sealed class SessionProvisioningWorker(
    IServiceScopeFactory scopeFactory, TimeProvider timeProvider, ILogger<SessionProvisioningWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var repository = scope.ServiceProvider.GetRequiredService<IGamingSessionRepository>();
                var session = await repository.ClaimNextAsync(timeProvider.GetUtcNow().UtcDateTime,
                    SessionProvisioningProcessor.LeaseDuration, stoppingToken);
                if (session is not null)
                {
                    await scope.ServiceProvider.GetRequiredService<SessionProvisioningProcessor>().ProcessAsync(session, stoppingToken);
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Session provisioning failed. Unfinished work will resume after the lease expires.");
            }

            await Task.Delay(TimeSpan.FromSeconds(1), timeProvider, stoppingToken);
        }
    }
}
