using k8s.Models;

namespace CloudGameShare.GamingSession.Infra.Services.Provisioning.KubernetesSession;

internal static class SessionResources
{
    public const string SessionLabel = "cloudgameshare.io/session-id";
    public const string ManagedByLabel = "app.kubernetes.io/managed-by";
    public const string Manager = "cloudgameshare-session";
    public static string Name(Guid id) => $"game-{id:N}";
    public static Dictionary<string, string> Labels(Guid id) => new()
    {
        [SessionLabel] = id.ToString("N"), [ManagedByLabel] = Manager
    };
    public static bool Owns(V1ObjectMeta? metadata, Guid id)
        => metadata?.Labels is { } labels
            && labels.TryGetValue(ManagedByLabel, out var manager) && manager == Manager
            && labels.TryGetValue(SessionLabel, out var sessionId) && sessionId == id.ToString("N");
}
