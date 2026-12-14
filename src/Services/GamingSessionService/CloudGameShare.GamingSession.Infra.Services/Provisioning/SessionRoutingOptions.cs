namespace CloudGameShare.GamingSession.Infra.Services.Provisioning;

internal sealed class SessionRoutingOptions
{
    public bool Enabled { get; set; }
    public string PublicBaseUrl { get; set; } = "http://sessions.localhost:18082";
    public string IngressClassName { get; set; } = "traefik";
    public string? TlsSecretName { get; set; }

    public void Validate()
    {
        if (!Enabled) return;
        if (!Uri.TryCreate(PublicBaseUrl, UriKind.Absolute, out var origin)
            || origin.Scheme is not ("http" or "https") || origin.HostNameType != UriHostNameType.Dns
            || origin.Host.Length > 220 || !string.IsNullOrEmpty(origin.UserInfo)
            || !System.Text.RegularExpressions.Regex.IsMatch(origin.Host, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*\z")
            || origin.AbsolutePath != "/" || !string.IsNullOrEmpty(origin.Query) || !string.IsNullOrEmpty(origin.Fragment)
            || string.IsNullOrWhiteSpace(IngressClassName))
            throw new InvalidOperationException("SessionRouting requires an HTTP(S) PublicBaseUrl with a DNS hostname, no path or credentials, and an IngressClassName.");
        if (origin.Scheme == "http" && !string.IsNullOrWhiteSpace(TlsSecretName))
            throw new InvalidOperationException("Configure an HTTPS PublicBaseUrl when supplying a session ingress TLS secret.");
    }

    public Uri GetPublicUri(Guid sessionId)
    {
        var address = new UriBuilder(PublicBaseUrl);
        address.Host = $"{sessionId:N}.{address.Host}";
        return address.Uri;
    }
}
