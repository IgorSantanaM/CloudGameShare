using CloudGameShare.GamingSession.Application.Exceptions;
using CloudGameShare.GamingSession.Application.Features.Sessions.Commands.CreateSession;
using CloudGameShare.GamingSession.Application.Features.Sessions.DTOs;
using CloudGameShare.GamingSession.Application.Services;
using CloudGameShare.GamingSession.Domain.Sessions;
using CloudGameShare.GamingSession.Domain.Sessions.Events;
using CloudGameShare.GamingSession.Infra.Services.Provisioning;
using CloudGameShare.GamingSession.Infra.Services.Provisioning.KubernetesSession;
using Xunit;

namespace CloudGameShare.GamingSession.Tests;

public sealed class SessionFlowTests
{
    internal static readonly SessionLaunchSpec LaunchSpec = new("413150", SessionRuntime.LinuxNative, null, 2, 4, 1, 5);

    [Fact]
    public async Task IdempotentCreationUsesTheSameDurableIdAndRejectsDifferentGames()
    {
        var repository = new MemoryRepository();
        var cache = new MemoryCache();
        var handler = new CreateSessionCommandHandler(repository, new Catalog(),
            new SessionSettings(true, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1)), TimeProvider.System, cache);
        var request = new CreateSessionCommand("player-a", Guid.NewGuid(), Guid.NewGuid());
        var first = await handler.Handle(request, default);
        Assert.NotEqual(Guid.Empty, first.Id);
        Assert.Equal(first, await handler.Handle(request, default));
        Assert.Single(repository.Sessions);
        var created = Assert.IsType<GameSessionCreated>(Assert.Single(repository.Sessions[0].DomainEvents));
        Assert.Equal(first.Id, created.Id);
        await Assert.ThrowsAsync<SessionRequestException>(() => handler.Handle(request with { GameId = Guid.NewGuid() }, default));
        cache.Items.Clear();
        Assert.Equal(first, await handler.Handle(request, default));
        Assert.Single(cache.Items);
        var otherOwner = await handler.Handle(request with { OwnerId = "player-b" }, default);
        Assert.NotEqual(first.Id, otherOwner.Id);
    }

    [Fact]
    public async Task NonIdempotentRequestsHaveDistinctIds()
    {
        var repository = new MemoryRepository();
        var handler = new CreateSessionCommandHandler(repository, new Catalog(),
            new SessionSettings(true, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1)), TimeProvider.System, new MemoryCache());
        var request = new CreateSessionCommand("player", Guid.NewGuid(), null);
        Assert.NotEqual((await handler.Handle(request, default)).Id, (await handler.Handle(request, default)).Id);
    }

    [Fact]
    public async Task ProvisioningDeadlineFinishesAndDeletesBeforeSessionLifetime()
    {
        var now = DateTime.UtcNow;
        var session = new GameSession(Guid.NewGuid(), "player", Guid.NewGuid(), LaunchSpec, now.AddMinutes(-2), now.AddMinutes(-1), now.AddHours(1));
        var provisioner = new Provisioner();
        var repository = new MemoryRepository();
        await new SessionProvisioningProcessor(repository, provisioner, TimeProvider.System).ProcessAsync(session, default);
        Assert.Equal(SessionStatus.Failed, session.Status);
        Assert.Equal("Provisioning timed out.", session.FailureReason);
        Assert.Null(session.NextActionAtUtc);
        Assert.Contains(session.Id, provisioner.Deleted);
        Assert.Equal(1, repository.Completions);
    }

    [Fact]
    public async Task ReadySessionContinuesMonitoringUntilExpiryAndCleansUp()
    {
        var clock = new Clock();
        var now = clock.GetUtcNow().UtcDateTime;
        var session = new GameSession(Guid.NewGuid(), "player", Guid.NewGuid(), LaunchSpec, now, now.AddMinutes(1), now.AddMinutes(2));
        var provisioner = new Provisioner { State = PodState.Ready };
        var repository = new MemoryRepository();
        var processor = new SessionProvisioningProcessor(repository, provisioner, clock);
        await processor.ProcessAsync(session, default);
        Assert.Equal(SessionStatus.Ready, session.Status);
        Assert.NotNull(session.NextActionAtUtc);
        clock.Advance(TimeSpan.FromMinutes(3));
        await processor.ProcessAsync(session, default);
        Assert.Equal(SessionStatus.Ended, session.Status);
        Assert.Null(session.NextActionAtUtc);
        Assert.Contains(session.Id, provisioner.Deleted);
    }

    [Fact]
    public async Task ProvisionerFailureIsPropagatedForRetry()
    {
        var now = DateTime.UtcNow;
        var session = new GameSession(Guid.NewGuid(), "player", Guid.NewGuid(), LaunchSpec, now, now.AddMinutes(1), now.AddHours(1)); 
        var repository = new MemoryRepository();
        var processor = new SessionProvisioningProcessor(repository, new Provisioner { ThrowOnObserve = true }, TimeProvider.System);
        await Assert.ThrowsAsync<InvalidOperationException>(() => processor.ProcessAsync(session, default));
        Assert.Equal(0, repository.Completions);
        Assert.NotNull(session.NextActionAtUtc);
    }

    internal sealed class Catalog : ICatalogSessionClient
    {
        public Task<SessionLaunchSpec> GetGameForSessionAsync(Guid gameId, CancellationToken cancellationToken) => Task.FromResult(LaunchSpec);
    }

    internal sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }

    internal sealed class Provisioner : IKubernetesSessionProvisioner
    {
        public PodState State { get; set; } = PodState.Waiting;
        public bool ThrowOnObserve { get; set; }
        public List<Guid> Deleted { get; } = [];
        public Task<PodState> ObserveAsync(GameSession session, CancellationToken cancellationToken)
            => ThrowOnObserve ? throw new InvalidOperationException("Transient cluster failure") : Task.FromResult(State);
        public Task DeleteAsync(Guid id, CancellationToken cancellationToken) { Deleted.Add(id); return Task.CompletedTask; }
    }

    private sealed class MemoryCache : ISessionCreationCache
    {
        public Dictionary<Guid, SessionStatusDto> Items { get; } = [];
        public Task<SessionStatusDto?> GetAsync(Guid sessionId, CancellationToken cancellationToken)
            => Task.FromResult(Items.GetValueOrDefault(sessionId));
        public Task SetAsync(SessionStatusDto session, CancellationToken cancellationToken) { Items[session.Id] = session; return Task.CompletedTask; }
    }

    private sealed class MemoryRepository : IGamingSessionRepository
    {
        public List<GameSession> Sessions { get; } = [];
        public int Completions { get; private set; }
        public Task<GameSession?> GetByIdAsync(Guid id, string ownerId, CancellationToken cancellationToken)
            => Task.FromResult(Sessions.Find(session => session.Id == id && session.OwnerId == ownerId));
        public Task<GameSession?> GetActiveByGameAsync(Guid gameId, string ownerId, DateTime now, CancellationToken cancellationToken)
            => Task.FromResult(Sessions.Where(session => session.GameId == gameId && session.OwnerId == ownerId
                && session.ExpiresAtUtc > now && (session.Status == SessionStatus.Ready
                    || session.Status is SessionStatus.Pending or SessionStatus.Provisioning && session.ProvisionByUtc > now))
                .OrderByDescending(session => session.Status).ThenByDescending(session => session.CreatedAtUtc).FirstOrDefault());
        public Task<GameSession> AddAsync(GameSession session, CancellationToken cancellationToken) { Sessions.Add(session); return Task.FromResult(session); }
        public Task<GameSession?> ClaimNextAsync(DateTime now, TimeSpan leaseDuration, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<GameSession?> ClaimAsync(Guid id, string ownerId, DateTime now, TimeSpan leaseDuration, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CompleteClaimAsync(GameSession session, CancellationToken cancellationToken) { Completions++; return Task.CompletedTask; }
    }
}
