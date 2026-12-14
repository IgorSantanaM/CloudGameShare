using CloudGameShare.Catalog.Contracts;
using CloudGameShare.GamingSession.Application.Services;
using CloudGameShare.GamingSession.Infra.Services.Catalog;
using CloudGameShare.GamingSession.Infra.Services.Exceptions;
using CloudGameShare.GamingSession.Infra.Services.Provisioning;
using CloudGameShare.GamingSession.Infra.Services.Provisioning.KubernetesSession;
using k8s;
using MassTransit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using StackExchange.Redis;
using CloudGameShare.GamingSession.Infra.Services.Caching;

namespace CloudGameShare.GamingSession.Infra.Services;

public static class DependencyInjection
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddGamingSessionServices(IConfiguration configuration)
        {
            var catalogAddress = configuration["Catalog:GrpcAddress"]
                ?? throw new InvalidOperationException("Configure Catalog:GrpcAddress.");

            services.AddGrpcClient<CatalogSessions.CatalogSessionsClient>(options => options.Address = new Uri(catalogAddress));

            services.AddScoped<ICatalogSessionClient, GrpcCatalogSessionClient>();
            var routing = configuration.GetSection("SessionRouting").Get<SessionRoutingOptions>() ?? new SessionRoutingOptions();
            routing.Validate();
            services.AddSingleton(routing);
            services.AddSingleton<ISessionConnectionProvider>(new SessionConnectionProvider(
                configuration.GetSection("SessionConnections:Routes").Get<SessionConnectionRoute[]>() ?? [], routing));

            var provisioning = configuration.GetSection(ProvisioningOptions.SectionName).Get<ProvisioningOptions>() ?? new ProvisioningOptions();

            var enabled = provisioning.Enabled ?? !string.IsNullOrWhiteSpace(provisioning.Image);

            if (provisioning.TimeoutSeconds <= 0 || provisioning.SessionLifetimeSeconds < provisioning.TimeoutSeconds)
                throw new ResourceNotConfiguredException("Provisioning timeout must be positive and cannot exceed session lifetime.");

            services.AddSingleton(new SessionSettings(enabled, TimeSpan.FromSeconds(provisioning.TimeoutSeconds),
                TimeSpan.FromSeconds(provisioning.SessionLifetimeSeconds)));

            services.AddSingleton<IConnectionMultiplexer>(_ =>
            {
                var options = ConfigurationOptions.Parse(configuration.GetConnectionString("Redis")
                    ?? throw new InvalidOperationException("Configure Redis connection string."));
                options.AbortOnConnectFail = false;
                return ConnectionMultiplexer.Connect(options);
            });
            services.AddSingleton<ISessionCreationCache, RedisSessionCreationCache>();

            if (!enabled)
                return services;

            if (routing.Enabled && provisioning.SelkiesEnableHttps)
                throw new InvalidOperationException("Session routing terminates TLS at the ingress. Set Provisioning:SelkiesEnableHttps=false for its HTTP upstream.");

            if (string.IsNullOrWhiteSpace(provisioning.Image))
                provisioning.Image = ProvisioningOptions.DefaultImage;

            if (string.IsNullOrWhiteSpace(provisioning.Namespace) || string.IsNullOrWhiteSpace(provisioning.GpuResourceName)
                || provisioning.ReadinessPort is < 1 or > 65535 || !provisioning.ReadinessPath.StartsWith('/'))
                throw new ResourceNotConfiguredException("Configure the provisioning namespace, GPU resource, and HTTP readiness probe.");

            if (provisioning.PlayerStorageGiB is <= 0
                || provisioning.PlayerStorageGiB is null && !string.IsNullOrWhiteSpace(provisioning.PlayerStorageClass))
                throw new ResourceNotConfiguredException("Set Provisioning:PlayerStorageGiB to a positive size to enable player storage.");

            if (provisioning.PlayerStorageAccessMode is not ("ReadWriteOncePod" or "ReadWriteOnce"))
                throw new ResourceNotConfiguredException("Player storage access mode must be ReadWriteOncePod or ReadWriteOnce.");

            if (provisioning.AllowUnconfinedSeccomp && !string.IsNullOrWhiteSpace(provisioning.SeccompLocalhostProfile))
                throw new ResourceNotConfiguredException("Choose either a local seccomp profile or unconfined seccomp.");

            if (!string.IsNullOrWhiteSpace(provisioning.WslDxcoreLibraryPath) && !provisioning.WslDxcoreLibraryPath.StartsWith('/'))
                throw new ResourceNotConfiguredException("The WSL DXCore library path must be an absolute path on the Kubernetes node.");

            if (provisioning.RuntimeStorageOverheadGiB < 0)
                throw new ResourceNotConfiguredException("Runtime storage overhead cannot be negative.");

            services.AddSingleton(provisioning);
            services.AddSingleton<IKubernetes>(_ => new Kubernetes(CreateKubeConfig(provisioning)));

            services.AddSingleton<IKubernetesSessionProvisioner, KubernetesSessionProvisioner>();
            services.AddSingleton<KubernetesSessionRouter>();
            services.AddScoped<SessionProvisioningProcessor>();
            services.AddHostedService<SessionReconciliationWorker>();

            return services;
        }

        public IServiceCollection AddMassTransitConfiguration(IConfiguration configuration)
        {
            services.AddMassTransit(x =>
            {
                if (services.Any(service => service.ServiceType == typeof(IKubernetesSessionProvisioner)))
                    x.AddConsumer<SessionProvisioningConsumer>().Endpoint(endpoint =>
                        endpoint.Name = configuration["Messaging:ProvisioningQueue"] ?? "gaming-session-provisioning");

                x.AddConfigureEndpointsCallback((context, name, cfg) => cfg.UseMongoDbOutbox(context));
                x.AddMongoDbOutbox(o =>
                {
                    o.QueryDelay = TimeSpan.FromSeconds(1);

                    o.ClientFactory(provider => provider.GetRequiredService<IMongoClient>());
                    o.DatabaseFactory(provider => provider.GetRequiredService<IMongoDatabase>());

                    ///<summary>
                    /// Since we're talking about infra provisioning, we want to make sure that duplicate messages are not processed within a reasonable time window.
                    ///</summary>
                    o.DuplicateDetectionWindow = TimeSpan.FromHours(24);

                    o.UseBusOutbox();
                });

                x.UsingRabbitMq((context, cfg) =>
                {
                    var rabbitmqConnection = configuration.GetConnectionString("RabbitMQ")
                        ?? throw new InvalidOperationException("Configure RabbitMQ connection string.");

                    cfg.Host(rabbitmqConnection);

                    cfg.UseMessageRetry(r => r.Interval(3, TimeSpan.FromSeconds(5)));

                    cfg.ConfigureEndpoints(context);
                });

            });

            return services;
        }
    }


    private static KubernetesClientConfiguration CreateKubeConfig(ProvisioningOptions provisioning)
    {
        if (KubernetesClientConfiguration.IsInCluster())
            return KubernetesClientConfiguration.InClusterConfig();

        if (string.IsNullOrWhiteSpace(provisioning.KubeContext))
            throw new InvalidOperationException("Configure Provisioning:KubeContext when provisioning outside Kubernetes.");

        return KubernetesClientConfiguration.BuildConfigFromConfigFile(
            provisioning.KubeConfigPath ?? KubernetesClientConfiguration.KubeConfigDefaultLocation,
            provisioning.KubeContext);
    }
}
