using CloudGameShare.GamingSession.Domain.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CloudGameShare.GamingSession.Infra.Services.Provisioning;

internal sealed class SessionReconciliationWorker(
    IServiceScopeFactory scopeFactory, TimeProvider timeProvider, ILogger<SessionReconciliationWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(1);
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var repository = scope.ServiceProvider.GetRequiredService<IGamingSessionRepository>();
                var session = await repository.ClaimNextAsync(timeProvider.GetUtcNow().UtcDateTime,
                    SessionProvisioningProcessor.LeaseDuration, stoppingToken);

                if (session is not null)
                {
                    var previousStatus = session.Status;
                    await scope.ServiceProvider.GetRequiredService<SessionProvisioningProcessor>()
                        .ProcessAsync(session, stoppingToken);
                    if (session.Status != previousStatus)
                        logger.LogInformation("Session {SessionId} changed from {PreviousStatus} to {Status}",
                            session.Id, previousStatus, session.Status);
                    delay = TimeSpan.Zero;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Session reconciliation failed; outstanding leases will be retried after expiry.");
                delay = TimeSpan.FromSeconds(5);
            }

            if (delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(delay, timeProvider, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }
}
