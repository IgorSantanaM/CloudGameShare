using CloudGameShare.GamingSession.Application.Features.Sessions.DTOs;

namespace CloudGameShare.GamingSession.Application.Services;

public interface ISessionCreationCache
{
    Task<SessionStatusDto?> GetAsync(Guid sessionId, CancellationToken cancellationToken);
    Task SetAsync(SessionStatusDto session, CancellationToken cancellationToken);
}
