using CloudGameShare.Domain.Core.Events;

namespace CloudGameShare.GamingSession.Domain.Sessions.Events
{
    public sealed record GameSessionFailed(Guid Id,
          string OwnerId,
          Guid GameId,
          SessionLaunchSpec LaunchSpec,
          DateTime CreatedAtUtc,
          DateTime ProvisionByUtc,
          DateTime ExpiresAtUtc,
          SessionStatus Status,
          DateTime? ReadyAtUtc,
          DateTime? EndedAtUtc,
          string? FailureReason,
          string? LeaseId,
          DateTime? LeaseUntilUtc) : Event<Guid>(Id);
}
