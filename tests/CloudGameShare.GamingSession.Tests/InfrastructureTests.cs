using CloudGameShare.GamingSession.Application;
using CloudGameShare.GamingSession.Application.Exceptions;
using CloudGameShare.GamingSession.Application.Features.Sessions.Commands.CreateSession;
using CloudGameShare.GamingSession.Application.Services;
using CloudGameShare.GamingSession.Domain.Sessions;
using CloudGameShare.GamingSession.Infra.Data;
using CloudGameShare.GamingSession.Infra.Services;
using CloudGameShare.GamingSession.Infra.Services.Provisioning;
using CloudGameShare.GamingSession.Infra.Services.Provisioning.KubernetesSession;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.Driver;
using StackExchange.Redis;
using Xunit;

namespace CloudGameShare.GamingSession.Tests;

public sealed class InfrastructureTests
{
    [InfrastructureFact]
    public async Task CreationCacheOutboxConsumerAndRecoveryUseRealInfrastructure()
    {
        var databaseName = $"session_tests_{Guid.NewGuid():N}";
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:GamingSessions"] = Environment.GetEnvironmentVariable("SESSION_TEST_MONGODB"),
            ["ConnectionStrings:Redis"] = Environment.GetEnvironmentVariable("SESSION_TEST_REDIS"),
            ["ConnectionStrings:RabbitMQ"] = Environment.GetEnvironmentVariable("SESSION_TEST_RABBITMQ"),
            ["MongoDBSettings:DatabaseName"] = databaseName,
            ["Messaging:ProvisioningQueue"] = databaseName,
            ["Catalog:GrpcAddress"] = "http://localhost:5001",
            ["Provisioning:Enabled"] = "false"
        });
        var clock = new SessionFlowTests.Clock();
        var provisioner = new SessionFlowTests.Provisioner();
        builder.Services.AddGamingSessionApplication().AddGamingSessionData(builder.Configuration)
            .AddGamingSessionServices(builder.Configuration);
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton(new SessionSettings(true, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(3)));
        builder.Services.AddSingleton<IKubernetesSessionProvisioner>(provisioner);
        builder.Services.AddScoped<SessionProvisioningProcessor>();
        builder.Services.AddSingleton<ICatalogSessionClient, SessionFlowTests.Catalog>();
        builder.Services.AddMassTransitConfiguration(builder.Configuration);
        using var host = builder.Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await host.Services.EnsureGamingSessionIndexesAsync(token);
        try
        {
            var request = new CreateSessionCommand($"test-player-{databaseName}", Guid.NewGuid(), Guid.NewGuid());
            async Task<Guid> CreateAsync(CreateSessionCommand command)
            {
                await using var scope = host.Services.CreateAsyncScope();
                var handler = ActivatorUtilities.CreateInstance<CreateSessionCommandHandler>(scope.ServiceProvider);
                return (await handler.Handle(command, token)).Id;
            }

            var ids = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => CreateAsync(request)));
            var id = ids[0];
            Assert.All(ids, value => Assert.Equal(id, value));
            var sessions = host.Services.GetRequiredService<IMongoCollection<GameSession>>();
            Assert.Equal(1, await sessions.CountDocumentsAsync(FilterDefinition<GameSession>.Empty, cancellationToken: token));
            var redis = host.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
            var cacheKey = $"idempotency:session:create:v1:{id:N}";
            Assert.True(await redis.KeyExistsAsync(cacheKey));
            Assert.InRange((await redis.KeyTimeToLiveAsync(cacheKey))!.Value.TotalHours, 23, 24);
            await Assert.ThrowsAsync<SessionRequestException>(() => CreateAsync(request with { GameId = Guid.NewGuid() }));
            await redis.KeyDeleteAsync(cacheKey);
            Assert.Equal(id, await CreateAsync(request));

            // Creation commits while the bus is offline. Starting it must deliver the saved outbox message.
            Assert.Equal(SessionStatus.Pending, (await sessions.Find(session => session.Id == id).SingleAsync(token)).Status);
            await host.StartAsync(token);

            async Task<GameSession> LoadAsync() => await sessions.Find(session => session.Id == id).SingleAsync(token);
            while ((await LoadAsync()).Status == SessionStatus.Pending)
                await Task.Delay(100, token);
            var provisioning = await LoadAsync();
            Assert.Equal(SessionStatus.Provisioning, provisioning.Status);
            Assert.Empty(provisioning.DomainEvents);

            // Duplicate notifications share the same lease and cannot claim future work.
            await using (var duplicateScope = host.Services.CreateAsyncScope())
            {
                Assert.Null(await duplicateScope.ServiceProvider.GetRequiredService<IGamingSessionRepository>()
                    .ClaimAsync(id, request.OwnerId, clock.GetUtcNow().UtcDateTime,
                        SessionProvisioningProcessor.LeaseDuration, token));
            }

            // Exercise the same durable recovery path used by the hosted worker after a restart.
            clock.Advance(TimeSpan.FromSeconds(6));
            await using (var abandonedScope = host.Services.CreateAsyncScope())
            {
                Assert.NotNull(await abandonedScope.ServiceProvider.GetRequiredService<IGamingSessionRepository>()
                    .ClaimNextAsync(clock.GetUtcNow().UtcDateTime, SessionProvisioningProcessor.LeaseDuration, token));
            }
            await using (var competingScope = host.Services.CreateAsyncScope())
            {
                Assert.Null(await competingScope.ServiceProvider.GetRequiredService<IGamingSessionRepository>()
                    .ClaimNextAsync(clock.GetUtcNow().UtcDateTime, SessionProvisioningProcessor.LeaseDuration, token));
            }
            clock.Advance(SessionProvisioningProcessor.LeaseDuration.Add(TimeSpan.FromSeconds(1)));
            provisioner.State = PodState.Ready;
            await ProcessNextAsync(host.Services, clock, token);
            Assert.Equal(SessionStatus.Ready, (await LoadAsync()).Status);
            clock.Advance(TimeSpan.FromMinutes(4));
            await ProcessNextAsync(host.Services, clock, token);
            var ended = await LoadAsync();
            Assert.Equal(SessionStatus.Ended, ended.Status);
            Assert.Null(ended.NextActionAtUtc);
            Assert.Contains(id, provisioner.Deleted);
            await using var finishedScope = host.Services.CreateAsyncScope();
            Assert.Null(await finishedScope.ServiceProvider.GetRequiredService<IGamingSessionRepository>()
                .ClaimNextAsync(clock.GetUtcNow().UtcDateTime, TimeSpan.FromMinutes(1), token));
            await redis.KeyDeleteAsync(cacheKey);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
            await host.Services.GetRequiredService<IMongoClient>().DropDatabaseAsync(databaseName, CancellationToken.None);
        }
    }

    private static async Task ProcessNextAsync(IServiceProvider services, TimeProvider clock, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var session = await scope.ServiceProvider.GetRequiredService<IGamingSessionRepository>()
            .ClaimNextAsync(clock.GetUtcNow().UtcDateTime, SessionProvisioningProcessor.LeaseDuration, cancellationToken);
        Assert.NotNull(session);
        await scope.ServiceProvider.GetRequiredService<SessionProvisioningProcessor>().ProcessAsync(session, cancellationToken);
    }
}

internal sealed class InfrastructureFactAttribute : FactAttribute
{
    public InfrastructureFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SESSION_TEST_MONGODB")))
            Skip = "Set SESSION_TEST_MONGODB, SESSION_TEST_REDIS and SESSION_TEST_RABBITMQ to run infrastructure tests.";
    }
}
