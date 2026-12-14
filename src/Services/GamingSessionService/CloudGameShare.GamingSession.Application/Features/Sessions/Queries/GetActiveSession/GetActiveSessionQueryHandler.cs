using CloudGameShare.GamingSession.Application.Features.Sessions.DTOs;
using CloudGameShare.GamingSession.Application.Services;
using CloudGameShare.GamingSession.Domain.Sessions;
using MediatR;

namespace CloudGameShare.GamingSession.Application.Features.Sessions.Queries.GetActiveSession;

public sealed class GetActiveSessionQueryHandler(
    IGamingSessionRepository repository, ISessionConnectionProvider connections, TimeProvider timeProvider)
    : IRequestHandler<GetActiveSessionQuery, SessionStatusDto?>
{
    public async Task<SessionStatusDto?> Handle(GetActiveSessionQuery request, CancellationToken cancellationToken)
    {
        var session = await repository.GetActiveByGameAsync(request.GameId, request.OwnerId,
            timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
        return session is null ? null : SessionStatusDto.From(session) with { ConnectionUrl = connections.GetConnectionUrl(session) };
    }
}
