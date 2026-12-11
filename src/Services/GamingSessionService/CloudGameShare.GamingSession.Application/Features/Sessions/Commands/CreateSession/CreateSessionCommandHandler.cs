using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudGameShare.GamingSession.Application.Exceptions;
using CloudGameShare.GamingSession.Application.Features.Sessions.DTOs;
using CloudGameShare.GamingSession.Application.Services;
using CloudGameShare.GamingSession.Domain.Sessions;
using MediatR;
using StackExchange.Redis;

namespace CloudGameShare.GamingSession.Application.Features.Sessions.Commands.CreateSession;

public sealed class CreateSessionCommandHandler(
    IGamingSessionRepository repository,
    ICatalogSessionClient catalog,
    SessionSettings settings,
    TimeProvider timeProvider, IDatabaseAsync redis) : IRequestHandler<CreateSessionCommand, SessionStatusDto>
{
    public async Task<SessionStatusDto> Handle(CreateSessionCommand request, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();

        string? cacheKey = null;

        var fingerPrint = JsonSerializer.Serialize(request.GameId);

        if (request.IdempotencyKey is Guid key)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{request.OwnerId}:{key:D}"));
            id = new Guid(hash.AsSpan(0, 16));

            cacheKey = $"idempotency:session:create:{id:N}";

            try
            {
                // TODO Implement a proper distributed lock to avoid race conditions when multiple requests with the same idempotency key are processed concurrently. with Multi layer 
            }
            catch (RedisException ex)
            {
                throw new RedisException("Error while getting the cached session from Redis.", ex);
            }


            var existing = await repository.GetByIdAsync(id, request.OwnerId, cancellationToken);

            if (existing is not null)
                return CheckRequest(existing, request);
        }

        if (!settings.ProvisioningEnabled)
            throw new SessionRequestException(SessionRequestError.Unavailable, "Game provisioning is unavailable.");

        var launchSpec = await catalog.GetGameForSessionAsync(request.GameId, cancellationToken);

        var now = timeProvider.GetUtcNow().UtcDateTime;

        var session = new GameSession(request.OwnerId, request.GameId, launchSpec, now,
            now.Add(settings.ProvisioningTimeout), now.Add(settings.SessionLifetime));
        // Maybe publish a message via a broker to trigger provisioning instead of doing it here, but for now we can just let the worker pick it up.
        var saved = await repository.AddAsync(session, cancellationToken);
        return CheckRequest(saved, request);
    }

    private static SessionStatusDto CheckRequest(GameSession session, CreateSessionCommand request)
    {
        if (session.GameId != request.GameId)
            throw new SessionRequestException(SessionRequestError.Conflict, "This idempotency key was used for a different game.");

        return SessionStatusDto.From(session);
    }
}
