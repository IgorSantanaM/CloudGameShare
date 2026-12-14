using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using CloudGameShare.GamingSession.Application.Services;
using CloudGameShare.GamingSession.Domain.Sessions;
using CloudGameShare.GamingSession.Infra.Services;
using CloudGameShare.GamingSession.Infra.Services.Provisioning.KubernetesSession;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CloudGameShare.GamingSession.Tests;

public sealed class KubernetesRoutingTests
{
    [KubernetesRoutingFact]
    public async Task SharedGatewayIsolatesHttpAndWebSocketsAndRemovesEndedRoutes()
    {
        using var client = new Kubernetes(KubernetesClientConfiguration.BuildConfigFromConfigFile(
            currentContext: Environment.GetEnvironmentVariable("SESSION_TEST_KUBE_CONTEXT")));
        var testNamespace = $"session-routing-test-{Guid.NewGuid():N}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        await client.CoreV1.CreateNamespaceAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = testNamespace } }, cancellationToken: token);
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Catalog:GrpcAddress"] = "http://localhost:5001",
                ["Provisioning:Enabled"] = "true",
                ["Provisioning:Namespace"] = testNamespace,
                ["Provisioning:SelkiesEnableHttps"] = "false",
                ["SessionRouting:Enabled"] = "true",
                ["SessionRouting:PublicBaseUrl"] = "http://sessions.localhost:18082"
            }).Build();
            using var services = new ServiceCollection().AddGamingSessionServices(configuration).AddSingleton<IKubernetes>(client).BuildServiceProvider();
            var provisioner = services.GetRequiredService<IKubernetesSessionProvisioner>();
            var connections = services.GetRequiredService<ISessionConnectionProvider>();
            var now = DateTime.UtcNow;
            var sessions = Enumerable.Range(0, 2).Select(index => new GameSession(Guid.NewGuid(), $"routing-test-player-{index}",
                Guid.NewGuid(), SessionFlowTests.LaunchSpec, now, now.AddMinutes(2), now.AddMinutes(5))).ToArray();
            foreach (var session in sessions)
            {
                await client.CoreV1.CreateNamespacedPodAsync(BackendPod(session), testNamespace, cancellationToken: token);
                while (await provisioner.ObserveAsync(session, token) != PodState.Ready)
                    await Task.Delay(300, token);
                session.Schedule(SessionStatus.Ready, DateTime.UtcNow.AddSeconds(5), DateTime.UtcNow);
            }

            // Connect to the loopback gateway while preserving each URL's Host header and WebSocket origin.
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectCallback = async (_, cancellationToken) =>
                {
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    try { await socket.ConnectAsync(IPAddress.Loopback, 18082, cancellationToken); return new NetworkStream(socket, ownsSocket: true); }
                    catch { socket.Dispose(); throw; }
                }
            };
            using var http = new HttpClient(handler, disposeHandler: false);
            foreach (var session in sessions)
            {
                var address = Assert.IsType<string>(connections.GetConnectionUrl(session));
                HttpResponseMessage response;
                do
                {
                    response = await http.GetAsync(address, token);
                    if (response.StatusCode == HttpStatusCode.OK) break;
                    response.Dispose();
                    await Task.Delay(300, token);
                } while (true);
                using (response)
                    Assert.Equal(session.Id.ToString("N"), await response.Content.ReadAsStringAsync(token));
                using var socket = new ClientWebSocket();
                var websocketUrl = new UriBuilder(address) { Scheme = "ws", Path = "/ws" }.Uri;
                await socket.ConnectAsync(websocketUrl, http, token);
                await socket.SendAsync(Encoding.UTF8.GetBytes("hello"), WebSocketMessageType.Text, true, token);
                var buffer = new byte[256];
                var received = await socket.ReceiveAsync(buffer, token);
                Assert.Equal($"{session.Id:N}:hello", Encoding.UTF8.GetString(buffer, 0, received.Count));
            }
            foreach (var session in sessions)
            {
                await provisioner.DeleteAsync(session.Id, token);
                var name = $"game-{session.Id:N}";
                var servicesLeft = await client.CoreV1.ListNamespacedServiceAsync(testNamespace, cancellationToken: token);
                Assert.DoesNotContain(servicesLeft.Items, service => service.Metadata.Name == name);
                var ingressesLeft = await client.NetworkingV1.ListNamespacedIngressAsync(testNamespace, cancellationToken: token);
                Assert.DoesNotContain(ingressesLeft.Items, ingress => ingress.Metadata.Name == name);
            }
            using var unknown = await http.GetAsync($"http://{Guid.NewGuid():N}.sessions.localhost:18082/", token);
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }
        finally
        {
            await client.CoreV1.DeleteNamespaceAsync(testNamespace, cancellationToken: CancellationToken.None);
        }
    }

    private static V1Pod BackendPod(GameSession session) => new()
    {
        ApiVersion = "v1", Kind = "Pod",
        Metadata = new V1ObjectMeta
        {
            Name = $"game-{session.Id:N}", Labels = new Dictionary<string, string>
            {
                ["cloudgameshare.io/session-id"] = session.Id.ToString("N"),
                ["app.kubernetes.io/managed-by"] = "cloudgameshare-session"
            }
        },
        Spec = new V1PodSpec
        {
            RestartPolicy = "Never", AutomountServiceAccountToken = false,
            Containers = [new V1Container
            {
                Name = "routing-test", Image = "cloudgameshare/steam-selkies:local", ImagePullPolicy = "IfNotPresent",
                Command = ["python3", "-u", "-c", Server],
                Env = [new V1EnvVar { Name = "TEST_SESSION_ID", Value = session.Id.ToString("N") }],
                Ports = [new V1ContainerPort { Name = "selkies", ContainerPort = 8080 }],
                Resources = new V1ResourceRequirements
                {
                    Requests = new Dictionary<string, ResourceQuantity> { ["cpu"] = new("10m"), ["memory"] = new("32Mi") },
                    Limits = new Dictionary<string, ResourceQuantity> { ["cpu"] = new("100m"), ["memory"] = new("128Mi") }
                },
                ReadinessProbe = new V1Probe { HttpGet = new V1HTTPGetAction { Path = "/", Port = 8080 }, PeriodSeconds = 1 }
            }]
        }
    };

    private const string Server = """
        import base64, hashlib, http.server, os
        identity = os.environ['TEST_SESSION_ID']
        class Handler(http.server.BaseHTTPRequestHandler):
            def do_GET(self):
                if self.headers.get('Upgrade', '').lower() == 'websocket':
                    key = self.headers['Sec-WebSocket-Key'] + '258EAFA5-E914-47DA-95CA-C5AB0DC85B11'
                    self.send_response(101)
                    self.send_header('Upgrade', 'websocket')
                    self.send_header('Connection', 'Upgrade')
                    self.send_header('Sec-WebSocket-Accept', base64.b64encode(hashlib.sha1(key.encode()).digest()).decode())
                    self.end_headers()
                    frame = self.rfile.read(2)
                    size = frame[1] & 127
                    mask = self.rfile.read(4)
                    data = self.rfile.read(size)
                    data = bytes(value ^ mask[index % 4] for index, value in enumerate(data))
                    answer = identity.encode() + b':' + data
                    self.wfile.write(bytes([129, len(answer)]) + answer)
                    self.wfile.flush()
                else:
                    data = identity.encode()
                    self.send_response(200)
                    self.send_header('Content-Length', str(len(data)))
                    self.end_headers()
                    self.wfile.write(data)
        http.server.ThreadingHTTPServer(('0.0.0.0', 8080), Handler).serve_forever()
        """;
}

internal sealed class KubernetesRoutingFactAttribute : FactAttribute
{
    public KubernetesRoutingFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SESSION_TEST_KUBE_CONTEXT")))
            Skip = "Set SESSION_TEST_KUBE_CONTEXT and start the local session gateway to run live Kubernetes routing tests.";
    }
}
