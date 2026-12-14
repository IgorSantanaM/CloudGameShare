using CloudGameShare.GamingSession.Domain.Sessions;
using CloudGameShare.GamingSession.Infra.Services.Provisioning.KubernetesSession;

namespace CloudGameShare.GamingSession.Infra.Services.Provisioning;

public sealed class SessionProvisioningProcessor(
    IGamingSessionRepository repository, IKubernetesSessionProvisioner provisioner, TimeProvider timeProvider)
{
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    public async Task ProcessAsync(GameSession session, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        timeout.CancelAfter(TimeSpan.FromSeconds(20));

        var token = timeout.Token;

        var now = timeProvider.GetUtcNow().UtcDateTime;

        if (session.Status is SessionStatus.Ended or SessionStatus.Failed)
        {
            await provisioner.DeleteAsync(session.Id, token);
            session.SetNextActionAtUtc(null);
        }
        else if (now >= session.ExpiresAtUtc || session.ReadyAtUtc is null && now >= session.ProvisionByUtc)
        {
            await FinishAsync(session, now, session.ReadyAtUtc is null ? "Provisioning timed out." : null, token);
        }
        else
        {
            var pod = await provisioner.ObserveAsync(session, token);
            switch (pod)
            {
                case PodState.Failed:
                    await FinishAsync(session, now, "The game pod failed.", token);
                    break;
                case PodState.NameConflict:
                    session.Finish(now, "The game pod name is already in use.");
                    break;
                case PodState.Completed:
                case PodState.Missing when session.ReadyAtUtc is not null:
                    await FinishAsync(session, now, session.ReadyAtUtc is null ? "The game exited before it became ready." : null, token);
                    break;
                default:
                    session.Schedule(pod == PodState.Ready ? SessionStatus.Ready : SessionStatus.Provisioning,
                        now.Add(RetryDelay), now);
                    break;
            }
        }

        await repository.CompleteClaimAsync(session, token);
    }

    private async Task FinishAsync(GameSession session, DateTime now, string? reason, CancellationToken cancellationToken)
    {
        await provisioner.DeleteAsync(session.Id, cancellationToken);
        session.Finish(now, reason);
    }
}
