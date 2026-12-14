using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;

namespace CloudGameShare.GamingSession.Infra.Services.Provisioning.KubernetesSession;

internal sealed class KubernetesSessionRouter(IKubernetes kubernetes, ProvisioningOptions provisioning, SessionRoutingOptions routing)
{
    public async Task EnsureAsync(Guid id, V1Pod pod, CancellationToken cancellationToken)
    {
        if (!routing.Enabled) return;
        var metadata = new V1ObjectMeta
        {
            Name = SessionResources.Name(id),
            Labels = SessionResources.Labels(id),
            OwnerReferences = [new V1OwnerReference
            {
                ApiVersion = "v1", Kind = "Pod", Name = pod.Metadata.Name, Uid = pod.Metadata.Uid, Controller = true
            }]
        };
        var service = new V1Service
        {
            ApiVersion = "v1", Kind = "Service", Metadata = metadata,
            Spec = new V1ServiceSpec
            {
                Type = "ClusterIP", Selector = SessionResources.Labels(id),
                Ports = [new V1ServicePort { Name = "http", Port = 8080, TargetPort = "selkies", Protocol = "TCP" }]
            }
        };
        var existingService = await ReadServiceAsync(id, cancellationToken);
        if (existingService is null)
        {
            try
            {
                await kubernetes.CoreV1.CreateNamespacedServiceAsync(service, provisioning.Namespace, cancellationToken: cancellationToken);
            }
            catch (HttpOperationException exception) when (exception.Response.StatusCode == HttpStatusCode.Conflict)
            {
                existingService = await ReadServiceAsync(id, cancellationToken)
                    ?? throw new InvalidOperationException("The session service disappeared during creation.");
            }
        }
        if (existingService is not null)
        {
            RequireOwnership(existingService.Metadata, id);
            // Preserve the assigned ClusterIP and other immutable service fields.
            if (existingService.Spec.Type != "ClusterIP")
                throw new InvalidOperationException("The session service must be ClusterIP.");
            var needsUpdate = !SameSelector(existingService.Spec.Selector, service.Spec.Selector)
                || existingService.Spec.Ports.Count != 1 || existingService.Spec.Ports[0].Port != 8080
                || existingService.Spec.Ports[0].Protocol != "TCP"
                || existingService.Spec.Ports[0].TargetPort?.ToString() != "selkies"
                || existingService.Spec.PublishNotReadyAddresses == true
                || !HasPodOwner(existingService.Metadata, pod);
            if (needsUpdate)
            {
                existingService.Spec.Selector = service.Spec.Selector;
                existingService.Spec.Ports = service.Spec.Ports;
                existingService.Spec.PublishNotReadyAddresses = false;
                existingService.Metadata.OwnerReferences = metadata.OwnerReferences;
                await kubernetes.CoreV1.ReplaceNamespacedServiceAsync(existingService, metadata.Name, provisioning.Namespace,
                    cancellationToken: cancellationToken);
            }
        }

        var ingress = new V1Ingress
        {
            ApiVersion = "networking.k8s.io/v1", Kind = "Ingress",
            Metadata = new V1ObjectMeta
            {
                Name = metadata.Name, Labels = SessionResources.Labels(id), OwnerReferences = metadata.OwnerReferences
            },
            Spec = new V1IngressSpec
            {
                IngressClassName = routing.IngressClassName,
                Rules = [new V1IngressRule
                {
                    Host = routing.GetPublicUri(id).Host,
                    Http = new V1HTTPIngressRuleValue
                    {
                        Paths = [new V1HTTPIngressPath
                        {
                            Path = "/", PathType = "Prefix",
                            Backend = new V1IngressBackend
                            {
                                Service = new V1IngressServiceBackend
                                {
                                    Name = metadata.Name, Port = new V1ServiceBackendPort { Number = 8080 }
                                }
                            }
                        }]
                    }
                }],
                Tls = string.IsNullOrWhiteSpace(routing.TlsSecretName) ? null
                    : [new V1IngressTLS { Hosts = [routing.GetPublicUri(id).Host], SecretName = routing.TlsSecretName }]
            }
        };
        var existingIngress = await ReadIngressAsync(id, cancellationToken);
        if (existingIngress is null)
        {
            try
            {
                await kubernetes.NetworkingV1.CreateNamespacedIngressAsync(ingress, provisioning.Namespace, cancellationToken: cancellationToken);
            }
            catch (HttpOperationException exception) when (exception.Response.StatusCode == HttpStatusCode.Conflict)
            {
                existingIngress = await ReadIngressAsync(id, cancellationToken)
                    ?? throw new InvalidOperationException("The session ingress disappeared during creation.");
            }
        }
        if (existingIngress is not null)
        {
            RequireOwnership(existingIngress.Metadata, id);
            if (KubernetesJson.Serialize(existingIngress.Spec) != KubernetesJson.Serialize(ingress.Spec)
                || !HasPodOwner(existingIngress.Metadata, pod))
            {
                existingIngress.Spec = ingress.Spec;
                existingIngress.Metadata.OwnerReferences = metadata.OwnerReferences;
                await kubernetes.NetworkingV1.ReplaceNamespacedIngressAsync(existingIngress, metadata.Name, provisioning.Namespace,
                    cancellationToken: cancellationToken);
            }
        }
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!routing.Enabled) return;
        var ingress = await ReadIngressAsync(id, cancellationToken);
        if (SessionResources.Owns(ingress?.Metadata, id))
            await IgnoreMissingAsync(() => kubernetes.NetworkingV1.DeleteNamespacedIngressAsync(SessionResources.Name(id), provisioning.Namespace,
                new V1DeleteOptions { Preconditions = new V1Preconditions { Uid = ingress!.Metadata.Uid } }, cancellationToken: cancellationToken));
        var service = await ReadServiceAsync(id, cancellationToken);
        if (SessionResources.Owns(service?.Metadata, id))
            await IgnoreMissingAsync(() => kubernetes.CoreV1.DeleteNamespacedServiceAsync(SessionResources.Name(id), provisioning.Namespace,
                new V1DeleteOptions { Preconditions = new V1Preconditions { Uid = service!.Metadata.Uid } }, cancellationToken: cancellationToken));
    }

    private async Task<V1Service?> ReadServiceAsync(Guid id, CancellationToken token)
    {
        try { return await kubernetes.CoreV1.ReadNamespacedServiceAsync(SessionResources.Name(id), provisioning.Namespace, cancellationToken: token); }
        catch (HttpOperationException exception) when (exception.Response.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<V1Ingress?> ReadIngressAsync(Guid id, CancellationToken token)
    {
        try { return await kubernetes.NetworkingV1.ReadNamespacedIngressAsync(SessionResources.Name(id), provisioning.Namespace, cancellationToken: token); }
        catch (HttpOperationException exception) when (exception.Response.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private static async Task IgnoreMissingAsync(Func<Task> delete)
    {
        try { await delete(); }
        catch (HttpOperationException exception) when (exception.Response.StatusCode == HttpStatusCode.NotFound) { }
    }

    private static void RequireOwnership(V1ObjectMeta metadata, Guid id)
    {
        if (!SessionResources.Owns(metadata, id))
            throw new InvalidOperationException($"Session route resource '{metadata.Name}' belongs to another workload.");
    }

    private static bool HasPodOwner(V1ObjectMeta metadata, V1Pod pod)
        => metadata.OwnerReferences?.Any(owner => owner.Controller == true && owner.Kind == "Pod" && owner.Uid == pod.Metadata.Uid) == true;
    private static bool SameSelector(IDictionary<string, string>? actual, IDictionary<string, string> expected)
        => actual?.Count == expected.Count && expected.All(pair => actual.TryGetValue(pair.Key, out var value) && value == pair.Value);
}
