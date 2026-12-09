using CloudGameShare.Domain.Core.Events;

namespace CloudGameShare.GamingSession.Domain.Sessions.Events
{
    public sealed record GameSessionCreated(Guid Id,
        string OwnerId,
        Guid GameId,
        SessionLaunchSpec LaunchSpec,
        DateTime CreatedAtUtc,
        DateTime ProvisionByUtc,
        DateTime ExpiresAtUtc,
        SessionStatus Status = SessionStatus.Pending) : Event<Guid>(Id);
}
