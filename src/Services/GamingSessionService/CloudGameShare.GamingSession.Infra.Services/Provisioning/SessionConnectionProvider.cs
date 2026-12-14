using CloudGameShare.GamingSession.Application.Services;
using CloudGameShare.GamingSession.Domain.Sessions;

namespace CloudGameShare.GamingSession.Infra.Services.Provisioning;

internal sealed class SessionConnectionProvider : ISessionConnectionProvider
{
    private readonly SessionConnectionRoute[] routes;
    private readonly SessionRoutingOptions routing;

    public SessionConnectionProvider(SessionConnectionRoute[] routes, SessionRoutingOptions routing)
    {
        this.routing = routing;
        this.routes = routes.Where(route => !string.IsNullOrWhiteSpace(route.UrlTemplate)).ToArray();
        foreach (var route in this.routes)
        {
            if (!route.UrlTemplate.Contains("{sessionId}", StringComparison.Ordinal)
                && (string.IsNullOrWhiteSpace(route.OwnerId) || route.GameId is null || route.GameId == Guid.Empty))
                throw new InvalidOperationException("A shared desktop URL must be restricted to one owner and game; otherwise include {sessionId} in its URL template.");
            if (Resolve(route.UrlTemplate, Guid.Empty, Guid.Empty, "player") is null)
                throw new InvalidOperationException("Session connection URLs must be absolute HTTP(S) URLs without credentials and use only {sessionId}, {gameId}, or {ownerId} placeholders.");
        }
    }

    public string? GetConnectionUrl(GameSession session)
    {
        if (session.Status != SessionStatus.Ready)
            return null;
        if (routing.Enabled)
            return routing.GetPublicUri(session.Id).AbsoluteUri;
        var route = routes.FirstOrDefault(route =>
            (string.IsNullOrWhiteSpace(route.OwnerId) || route.OwnerId == session.OwnerId)
            && (route.GameId is null || route.GameId == session.GameId));
        return route is null ? null : Resolve(route.UrlTemplate, session.Id, session.GameId, session.OwnerId);
    }

    private static string? Resolve(string template, Guid sessionId, Guid gameId, string ownerId)
    {
        var url = template.Replace("{sessionId}", sessionId.ToString("D"), StringComparison.Ordinal)
            .Replace("{gameId}", gameId.ToString("D"), StringComparison.Ordinal)
            .Replace("{ownerId}", Uri.EscapeDataString(ownerId), StringComparison.Ordinal);
        return !url.Contains('{') && !url.Contains('}') && Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            && parsed.Scheme is "http" or "https" && string.IsNullOrEmpty(parsed.UserInfo)
            ? parsed.AbsoluteUri : null;
    }
}

internal sealed class SessionConnectionRoute
{
    public string? OwnerId { get; set; }
    public Guid? GameId { get; set; }
    public string UrlTemplate { get; set; } = "";
}
