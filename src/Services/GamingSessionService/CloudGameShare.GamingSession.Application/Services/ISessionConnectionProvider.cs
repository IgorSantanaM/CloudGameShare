using CloudGameShare.GamingSession.Domain.Sessions;

namespace CloudGameShare.GamingSession.Application.Services;

public interface ISessionConnectionProvider
{
    string? GetConnectionUrl(GameSession session);
}
