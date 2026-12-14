using CloudGameShare.GamingSession.Domain.Sessions;
using CloudGameShare.GamingSession.Domain.Sessions.Events;
using MassTransit;

namespace CloudGameShare.GamingSession.Infra.Services.Provisioning;

public sealed class SessionProvisioningConsumer(
    IGamingSessionRepository repository, SessionProvisioningProcessor processor, TimeProvider timeProvider)
    : IConsumer<GameSessionCreated>
{
    public async Task Consume(ConsumeContext<GameSessionCreated> context)
    {
        var session = await repository.ClaimAsync(context.Message.Id, context.Message.OwnerId,
            timeProvider.GetUtcNow().UtcDateTime, SessionProvisioningProcessor.LeaseDuration, context.CancellationToken);

        if (session is not null)
            await processor.ProcessAsync(session, context.CancellationToken);
    }
}
