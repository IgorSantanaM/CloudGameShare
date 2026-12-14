using CloudGameShare.BuildingBlocks.Domain.Exceptions;
using CloudGameShare.Domain.Core.Models;
using CloudGameShare.GamingSession.Domain.Sessions.Events;

namespace CloudGameShare.GamingSession.Domain.Sessions;

public sealed class GameSession : Entity<Guid>
{
    public string OwnerId { get; private set; }
    public Guid GameId { get; private set; }
    public SessionLaunchSpec LaunchSpec { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime ProvisionByUtc { get; private set; }
    public DateTime ExpiresAtUtc { get; private set; }
    public SessionStatus Status { get; private set; } = SessionStatus.Pending;
    public DateTime? ReadyAtUtc { get; private set; }
    public DateTime? EndedAtUtc { get; private set; }
    public string? FailureReason { get; private set; }
    public string? LeaseId { get; private set; }
    public DateTime? LeaseUntilUtc { get; private set; }
    public DateTime? NextActionAtUtc { get; private set; }

    private GameSession()
    {
        OwnerId = null!;
        LaunchSpec = null!;
    }

    public GameSession(string ownerId, Guid gameId, SessionLaunchSpec launchSpec, DateTime createdAtUtc,
        DateTime provisionByUtc, DateTime expiresAtUtc, Guid? id = null)
    {
        if(string.IsNullOrEmpty(ownerId)) 
            throw new DomainException("Owner ID cannot be null.");

        if(gameId == Guid.Empty)
            throw new DomainException("Game ID cannot be empty.");

        if(launchSpec is null)
            throw new DomainException("Launch specification cannot be null.");

        if(createdAtUtc == default)
            throw new DomainException("CreatedAtUtc cannot be default.");

        if(provisionByUtc == default)
            throw new DomainException("ProvisionByUtc cannot be default.");

        if(expiresAtUtc == default)
            throw new DomainException("ExpiresAtUtc cannot be default.");

        Id = id ?? Guid.NewGuid();
        if (Id == Guid.Empty)
            throw new DomainException("Session ID cannot be empty.");

        OwnerId = ownerId;
        GameId = gameId;
        LaunchSpec = launchSpec;
        CreatedAtUtc = createdAtUtc;
        ProvisionByUtc = provisionByUtc;
        ExpiresAtUtc = expiresAtUtc;
        NextActionAtUtc = createdAtUtc;

        var @event = new GameSessionCreated(Id, OwnerId, GameId, LaunchSpec, CreatedAtUtc, ProvisionByUtc, ExpiresAtUtc);

        AddDomainEvent(@event);
    }

    public void SetNextActionAtUtc(DateTime? nextActionAtUtc)
        => NextActionAtUtc = nextActionAtUtc;

    public void ReleaseLease()
    {
        LeaseId = null;
        LeaseUntilUtc = null;
    }

    public GameSession Schedule(SessionStatus status, DateTime nextActionAtUtc, DateTime now)
    {
        Status = status;
        NextActionAtUtc = nextActionAtUtc;
        if (status == SessionStatus.Ready)
            ReadyAtUtc ??= now;

        var @event = new GameSessionScheduled(Id, OwnerId, GameId, LaunchSpec, CreatedAtUtc, ProvisionByUtc, ExpiresAtUtc, status);
        AddDomainEvent(@event);

        return this;
    }

    public GameSession Finish(DateTime now, string? failureReason = null)
    {
        EndedAtUtc = now;
        FailureReason = failureReason;
        NextActionAtUtc = null;

        if (failureReason is null)
            SessionEnded(now);
        else
            SessionFailed(now, failureReason);

        return this;
    }

    private void SessionEnded(DateTime now)
    {
        Status = SessionStatus.Ended;
        var @event = new GameSessionEnded(Id, OwnerId, GameId, LaunchSpec, CreatedAtUtc, ProvisionByUtc, ExpiresAtUtc, Status, ReadyAtUtc, EndedAtUtc, FailureReason, LeaseId, LeaseUntilUtc);
        AddDomainEvent(@event);
    }

    private void SessionFailed(DateTime now, string failureReason)
    {
        Status = SessionStatus.Failed;
        var @event = new GameSessionFailed(Id, OwnerId, GameId, LaunchSpec, CreatedAtUtc, ProvisionByUtc, ExpiresAtUtc, Status, ReadyAtUtc, EndedAtUtc, FailureReason, LeaseId, LeaseUntilUtc);
        AddDomainEvent(@event);
    }
}
