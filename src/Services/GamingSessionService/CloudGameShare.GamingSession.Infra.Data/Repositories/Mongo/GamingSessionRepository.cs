using CloudGameShare.GamingSession.Domain.Sessions;
using MassTransit;
using MassTransit.MongoDbIntegration;
using MongoDB.Driver;

namespace CloudGameShare.GamingSession.Infra.Data.Repositories.Mongo;

internal sealed class GamingSessionRepository(
    IMongoCollection<GameSession> sessions, MongoDbContext context, IPublishEndpoint publisher) : IGamingSessionRepository
{
    private static readonly FilterDefinitionBuilder<GameSession> Filter = Builders<GameSession>.Filter;

    public async Task<GameSession?> GetActiveByGameAsync(Guid gameId, string ownerId, DateTime now, CancellationToken cancellationToken)
        => await sessions.Find(session => session.GameId == gameId && session.OwnerId == ownerId
                && session.ExpiresAtUtc > now
                && (session.Status == SessionStatus.Ready
                    || (session.Status == SessionStatus.Pending || session.Status == SessionStatus.Provisioning)
                        && session.ProvisionByUtc > now))
            // Among eligible states, Ready sorts before Provisioning and Pending.
            .SortByDescending(session => session.Status).ThenByDescending(session => session.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<GameSession?> GetByIdAsync(Guid id, string ownerId, CancellationToken cancellationToken)
    {
        var filter = Filter.Eq(session => session.Id, id) & Filter.Eq(session => session.OwnerId, ownerId);
        var query = context.Session is { IsInTransaction: true } transaction
            ? sessions.Find(transaction, filter) : sessions.Find(filter);
        return await query.FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<GameSession> AddAsync(GameSession session, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await InsertAsync(session, cancellationToken);
            }
            catch (MongoException exception) when (attempt < 4 && exception.HasErrorLabel("TransientTransactionError"))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50 * (attempt + 1)), cancellationToken);
                var existing = await GetByIdAsync(session.Id, session.OwnerId, cancellationToken);
                if (existing is not null)
                    return existing;
            }
        }
    }

    private async Task<GameSession> InsertAsync(GameSession session, CancellationToken cancellationToken)
    {
        await context.BeginTransaction(cancellationToken);
        try
        {
            await sessions.InsertOneAsync(context.Session!, session, cancellationToken: cancellationToken);
            await PublishEventsAsync(session, cancellationToken);
            await context.CommitTransaction(cancellationToken);
            session.ClearDomainEvents();
            return session;
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            await context.AbortTransaction(CancellationToken.None);
            return await GetByIdAsync(session.Id, session.OwnerId, cancellationToken) ?? throw new InvalidOperationException(
                "A duplicate session could not be loaded.", exception);
        }
        catch
        {
            await context.AbortTransaction(CancellationToken.None);
            throw;
        }
    }

    public Task<GameSession?> ClaimNextAsync(DateTime now, TimeSpan leaseDuration, CancellationToken cancellationToken)
        // MassTransit starts new sessions. Reconciliation only takes pending sessions once their deadline expires.
        => ClaimAsync(Due(now) & (Filter.Ne(session => session.Status, SessionStatus.Pending)
            | Filter.Lte(session => session.ProvisionByUtc, now)), now, leaseDuration, cancellationToken);

    public Task<GameSession?> ClaimAsync(Guid id, string ownerId, DateTime now, TimeSpan leaseDuration, CancellationToken cancellationToken)
        => ClaimAsync(Due(now) & Filter.Eq(session => session.Id, id) & Filter.Eq(session => session.OwnerId, ownerId),
            now, leaseDuration, cancellationToken);

    private async Task<GameSession?> ClaimAsync(FilterDefinition<GameSession> eligible, DateTime now, TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var lease = Builders<GameSession>.Update
            .Set(session => session.LeaseId, Guid.NewGuid().ToString("N"))
            .Set(session => session.LeaseUntilUtc, now.Add(leaseDuration));
        var options = new FindOneAndUpdateOptions<GameSession>
        {
            Sort = Builders<GameSession>.Sort.Ascending(session => session.NextActionAtUtc),
            ReturnDocument = ReturnDocument.After
        };
        return context.Session is { IsInTransaction: true } transaction
            ? await sessions.FindOneAndUpdateAsync(transaction, eligible, lease, options, cancellationToken)
            : await sessions.FindOneAndUpdateAsync(eligible, lease, options, cancellationToken);
    }

    public async Task CompleteClaimAsync(GameSession session, CancellationToken cancellationToken)
    {
        var leaseId = session.LeaseId ?? throw new InvalidOperationException("The session has no provisioning lease.");
        var ownsTransaction = context.Session?.IsInTransaction != true;
        if (ownsTransaction)
            await context.BeginTransaction(cancellationToken);
        try
        {
            session.ReleaseLease();
            var result = await sessions.ReplaceOneAsync(context.Session!,
                current => current.Id == session.Id && current.LeaseId == leaseId,
                session, cancellationToken: cancellationToken);
            if (result.MatchedCount != 1)
                throw new InvalidOperationException("The provisioning lease was lost.");
            await PublishEventsAsync(session, cancellationToken);
            if (ownsTransaction)
                await context.CommitTransaction(cancellationToken);
            session.ClearDomainEvents();
        }
        catch
        {
            if (ownsTransaction)
                await context.AbortTransaction(CancellationToken.None);
            throw;
        }
    }

    private async Task PublishEventsAsync(GameSession session, CancellationToken cancellationToken)
    {
        foreach (var domainEvent in session.DomainEvents)
            await publisher.Publish((object)domainEvent, domainEvent.GetType(), cancellationToken);
    }

    private static FilterDefinition<GameSession> Due(DateTime now)
        => Filter.Ne(session => session.NextActionAtUtc, null)
            & Filter.Lte(session => session.NextActionAtUtc, now)
            & (Filter.Eq(session => session.LeaseUntilUtc, null) | Filter.Lte(session => session.LeaseUntilUtc, now));
}
