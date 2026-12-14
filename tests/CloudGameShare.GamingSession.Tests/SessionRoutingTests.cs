using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using CloudGameShare.GamingSession.Application.Services;
using CloudGameShare.GamingSession.Domain.Sessions;
using CloudGameShare.GamingSession.Infra.Services;
using CloudGameShare.GamingSession.Infra.Services.Provisioning.KubernetesSession;
using k8s;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CloudGameShare.GamingSession.Tests;

public sealed class SessionRoutingTests
{
    [Fact]
    public async Task DifferentGamesAndOwnersGetDistinctRoutesToOnlyTheirPods()
    {
        using var cluster = new Cluster();
        using var services = Services(cluster);
        var provisioner = services.GetRequiredService<IKubernetesSessionProvisioner>();
        var connections = services.GetRequiredService<ISessionConnectionProvider>();
        var sessions = new[] { Session("player-one"), Session("player-two") };
        foreach (var session in sessions)
        {
            Assert.Null(connections.GetConnectionUrl(session));
            Assert.Equal(PodState.Ready, await provisioner.ObserveAsync(session, default));
            session.Schedule(SessionStatus.Ready, DateTime.UtcNow.AddSeconds(5), DateTime.UtcNow);
            Assert.Equal($"http://{session.Id:N}.sessions.localhost:18082/", connections.GetConnectionUrl(session));
            var name = $"game-{session.Id:N}";
            var service = cluster.Resource("services", name);
            Assert.Equal(session.Id.ToString("N"), service["spec"]!["selector"]!["cloudgameshare.io/session-id"]!.GetValue<string>());
            Assert.Equal("ClusterIP", service["spec"]!["type"]!.GetValue<string>());
            Assert.Equal("selkies", service["spec"]!["ports"]![0]!["targetPort"]!.GetValue<string>());
            var ingress = cluster.Resource("ingresses", name);
            Assert.Equal($"{session.Id:N}.sessions.localhost", ingress["spec"]!["rules"]![0]!["host"]!.GetValue<string>());
            Assert.Equal(name, ingress["spec"]!["rules"]![0]!["http"]!["paths"]![0]!["backend"]!["service"]!["name"]!.GetValue<string>());
            Assert.Equal("traefik", ingress["spec"]!["ingressClassName"]!.GetValue<string>());
            var podUid = cluster.Resource("pods", name)["metadata"]!["uid"]!.GetValue<string>();
            Assert.Equal(podUid, ingress["metadata"]!["ownerReferences"]![0]!["uid"]!.GetValue<string>());
            Assert.Equal(podUid, service["metadata"]!["ownerReferences"]![0]!["uid"]!.GetValue<string>());
        }
        Assert.NotEqual(connections.GetConnectionUrl(sessions[0]), connections.GetConnectionUrl(sessions[1]));
        sessions[0].Finish(DateTime.UtcNow);
        Assert.Null(connections.GetConnectionUrl(sessions[0]));
    }

    [Fact]
    public async Task ReconciliationReusesResourcesAndRepairsRoutingDrift()
    {
        using var cluster = new Cluster();
        using var services = Services(cluster);
        var provisioner = services.GetRequiredService<IKubernetesSessionProvisioner>();
        var session = Session("player");
        await provisioner.ObserveAsync(session, default);
        await provisioner.ObserveAsync(session, default);
        Assert.Equal(3, cluster.Creates);
        Assert.Equal(0, cluster.Updates);
        var name = $"game-{session.Id:N}";
        cluster.Resource("services", name)["spec"]!["selector"]!["cloudgameshare.io/session-id"] = "another-session";
        cluster.Resource("services", name)["spec"]!["ports"]![0]!["protocol"] = "UDP";
        cluster.Resource("ingresses", name)["spec"]!["rules"]![0]!["host"] = "wrong.localhost";
        await provisioner.ObserveAsync(session, default);
        Assert.Equal(2, cluster.Updates);
        Assert.Equal(session.Id.ToString("N"), cluster.Resource("services", name)["spec"]!["selector"]!["cloudgameshare.io/session-id"]!.GetValue<string>());
        Assert.Equal("TCP", cluster.Resource("services", name)["spec"]!["ports"]![0]!["protocol"]!.GetValue<string>());
        Assert.Equal($"{session.Id:N}.sessions.localhost", cluster.Resource("ingresses", name)["spec"]!["rules"]![0]!["host"]!.GetValue<string>());
    }

    [Fact]
    public async Task PartialCreationIsRecoveredAndCleanupWorksWhenThePodHasDisappeared()
    {
        using var cluster = new Cluster { FailNextIngressCreate = true };
        using var services = Services(cluster);
        var provisioner = services.GetRequiredService<IKubernetesSessionProvisioner>();
        var session = Session("player");
        await Assert.ThrowsAnyAsync<Exception>(() => provisioner.ObserveAsync(session, default));
        Assert.Equal(PodState.Ready, await provisioner.ObserveAsync(session, default));
        Assert.Equal(3, cluster.Creates);
        cluster.Remove("pods", $"game-{session.Id:N}");
        await provisioner.DeleteAsync(session.Id, default);
        Assert.Empty(cluster.Resources);
        Assert.Equal(2, cluster.Deletes);
        await provisioner.DeleteAsync(session.Id, default);
    }

    [Fact]
    public async Task UnmanagedResourcesAreNeverReplacedOrDeleted()
    {
        using var cluster = new Cluster();
        using var services = Services(cluster);
        var provisioner = services.GetRequiredService<IKubernetesSessionProvisioner>();
        var session = Session("player");
        await provisioner.ObserveAsync(session, default);
        cluster.Resource("services", $"game-{session.Id:N}")["metadata"]!["labels"]!["app.kubernetes.io/managed-by"] = "someone-else";
        await Assert.ThrowsAsync<InvalidOperationException>(() => provisioner.ObserveAsync(session, default));
        await provisioner.DeleteAsync(session.Id, default);
        Assert.Single(cluster.Resources);
        Assert.Equal("Service", cluster.Resources.Values.Single()["kind"]!.GetValue<string>());
    }

    [Fact]
    public async Task HttpsUsesTheConfiguredWildcardCertificate()
    {
        using var cluster = new Cluster();
        using var services = Services(cluster, "https://sessions.example.com", "session-wildcard-tls");
        var session = Session("player");
        await services.GetRequiredService<IKubernetesSessionProvisioner>().ObserveAsync(session, default);
        var tls = cluster.Resource("ingresses", $"game-{session.Id:N}")["spec"]!["tls"]![0]!;
        Assert.Equal("session-wildcard-tls", tls["secretName"]!.GetValue<string>());
        Assert.Equal($"{session.Id:N}.sessions.example.com", tls["hosts"]![0]!.GetValue<string>());
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("http://127.0.0.1:18082")]
    [InlineData("http://ubuntu:password@sessions.localhost")]
    [InlineData("http://sessions.localhost/path")]
    [InlineData("http://sessions.localhost/?token=x")]
    [InlineData("http://sessions.localhost/#anchor")]
    [InlineData("http://bad_name.localhost")]
    public void InvalidPublicOriginsFailAtStartup(string origin)
    {
        using var cluster = new Cluster();
        Assert.Throws<InvalidOperationException>(() => Services(cluster, origin));
    }

    private static GameSession Session(string owner)
    {
        var now = DateTime.UtcNow;
        return new GameSession(Guid.NewGuid(), owner, Guid.NewGuid(), SessionFlowTests.LaunchSpec,
            now, now.AddMinutes(10), now.AddHours(1));
    }

    private static ServiceProvider Services(Cluster cluster, string origin = "http://sessions.localhost:18082", string? tlsSecret = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Catalog:GrpcAddress"] = "http://localhost:5001",
            ["Provisioning:Enabled"] = "true",
            ["Provisioning:SelkiesEnableHttps"] = "false",
            ["SessionRouting:Enabled"] = "true",
            ["SessionRouting:PublicBaseUrl"] = origin,
            ["SessionRouting:TlsSecretName"] = tlsSecret
        }).Build();
        var client = new Kubernetes(new KubernetesClientConfiguration { Host = "http://localhost" }, cluster);
        return new ServiceCollection().AddGamingSessionServices(configuration).AddSingleton<IKubernetes>(client).BuildServiceProvider();
    }

    private sealed class Cluster : DelegatingHandler
    {
        public Dictionary<string, JsonObject> Resources { get; } = [];
        public int Creates { get; private set; }
        public int Updates { get; private set; }
        public int Deletes { get; private set; }
        public bool FailNextIngressCreate { get; set; }
        private static string Path(string kind, string name) => kind == "ingresses"
            ? $"/apis/networking.k8s.io/v1/namespaces/default/{kind}/{name}"
            : $"/api/v1/namespaces/default/{kind}/{name}";
        public JsonObject Resource(string kind, string name) => Resources[Path(kind, name)];
        public void Remove(string kind, string name) => Resources.Remove(Path(kind, name));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
                return Resources.TryGetValue(path, out var resource) ? Response(request, HttpStatusCode.OK, resource) : Response(request, HttpStatusCode.NotFound);
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            if (request.Method == HttpMethod.Delete)
            {
                if (!Resources.TryGetValue(path, out var resource)) return Response(request, HttpStatusCode.NotFound);
                Assert.Equal(resource["metadata"]!["uid"]!.GetValue<string>(), body["preconditions"]!["uid"]!.GetValue<string>());
                Resources.Remove(path);
                Deletes++;
                return Response(request, HttpStatusCode.OK, resource["kind"]!.GetValue<string>() != "Ingress" ? resource
                    : new JsonObject { ["kind"] = "Status", ["apiVersion"] = "v1", ["status"] = "Success" });
            }
            if (request.Method == HttpMethod.Post)
            {
                if (path.EndsWith("/ingresses") && FailNextIngressCreate)
                {
                    FailNextIngressCreate = false;
                    return Response(request, HttpStatusCode.ServiceUnavailable);
                }
                path += "/" + body["metadata"]!["name"]!.GetValue<string>();
                if (Resources.ContainsKey(path)) return Response(request, HttpStatusCode.Conflict);
                body["metadata"]!["uid"] = Guid.NewGuid().ToString();
                body["metadata"]!["resourceVersion"] = "1";
                if (body["kind"]!.GetValue<string>() == "Pod")
                    body["status"] = new JsonObject { ["phase"] = "Running", ["conditions"] = new JsonArray(new JsonObject { ["type"] = "Ready", ["status"] = "True" }) };
                Creates++;
            }
            else if (request.Method == HttpMethod.Put) Updates++;
            else throw new InvalidOperationException($"Unexpected request {request.Method} {path}");
            Resources[path] = body;
            return Response(request, HttpStatusCode.OK, body);
        }

        private static HttpResponseMessage Response(HttpRequestMessage request, HttpStatusCode status, JsonObject? body = null) => new(status)
        {
            RequestMessage = request,
            Content = new StringContent((body ?? new JsonObject { ["kind"] = "Status", ["apiVersion"] = "v1", ["code"] = (int)status }).ToJsonString(), Encoding.UTF8, "application/json")
        };
    }
}
