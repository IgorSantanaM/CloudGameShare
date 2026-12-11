using CloudGameShare.GamingSession.Domain.Sessions;
using CloudGameShare.GamingSession.Domain.Sessions.Events;
using CloudGameShare.GamingSession.Infra.Services.Provisioning.KubernetesSession;
using MassTransit;
using System;
using System.Collections.Generic;
using System.Data;
using System.Text;

namespace CloudGameShare.GamingSession.Infra.Services.Provisioning
{
    public sealed class SessionProvisioningConsumer(IGamingSessionRepository repository,
        IKubernetesSessionProvisioner provisioner) : IConsumer<GameSessionCreated>
    {
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
        public async Task Consume(ConsumeContext<GameSessionCreated> context)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                // Implement polly resilience patterns to handle transient failures and retries(retry pattern)

                var message = context.Message;

                await ProcessAsync(message, cts.Token);
            }
            catch(Exception exception) when (!cts.Token.IsCancellationRequested)
            {
                Console.WriteLine($"Error processing GameSessionCreated event: {exception.Message}");
                throw;
            }
        }

        private async Task ProcessAsync(GameSessionCreated message, CancellationToken cancellationToken)
        {
            var updatedGameSession = await repository.GetByIdAsync(message.Id, message.OwnerId, cancellationToken);

            if(updatedGameSession is null)
                throw new ArgumentException("GameSession not found for the provided ID and OwnerId.");

            try
            {
                updatedGameSession = await AdvanceAsync(updatedGameSession, cancellationToken);
            }
            catch(Exception ex) when(!cancellationToken.IsCancellationRequested)
            {
                Console.WriteLine($"Error advancing GameSession {message.Id}: {ex.Message}");
                // TODO: Implement retry logic or compensation actions if needed
            }
        }

        private async Task<GameSession> AdvanceAsync(GameSession session, CancellationToken cancellationToken)
        {
            var now = UtcNow();
            if (session.Status is SessionStatus.Failed)
            {
                await provisioner.DeleteAsync(session.Id, cancellationToken);
                return session;
            }

            if(now > session.ExpiresAtUtc)
            {
                return session.Finish(UtcNow(), "Provisioning timed out");
            }

            var pod = await provisioner.ObserveAsync(session, cancellationToken);

            return pod switch
            {
                PodState.Failed => session.Finish(now, "The game pod failed."),
                PodState.NameConflict => session.Finish(now, "The game pod name is already in use."),
                PodState.Completed or PodState.Missing when session.ReadyAtUtc is not null => session.Finish(now),
                PodState.Completed => session.Finish(now, "The game exited before it became ready."),
                PodState.Ready => session.Schedule(SessionStatus.Ready, now.Add(RetryDelay), now),
                _ => session.Schedule(SessionStatus.Provisioning, now.Add(RetryDelay), now)
            };

        }

        private DateTime UtcNow() => DateTime.UtcNow;
    }
}
