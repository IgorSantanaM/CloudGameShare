using System.Text.Json;
using CloudGameShare.GamingSession.Application.Features.Sessions.DTOs;
using CloudGameShare.GamingSession.Application.Services;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace CloudGameShare.GamingSession.Infra.Services.Caching;

internal sealed class RedisSessionCreationCache(
    IConnectionMultiplexer connection, ILogger<RedisSessionCreationCache> logger) : ISessionCreationCache
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    public async Task<SessionStatusDto?> GetAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        try
        {
            var value = await connection.GetDatabase().StringGetAsync(Key(sessionId)).WaitAsync(cancellationToken);
            return value.IsNullOrEmpty ? null : JsonSerializer.Deserialize<SessionStatusDto>(value.ToString());
        }
        catch (Exception exception) when (exception is RedisException or JsonException)
        {
            logger.LogWarning(exception, "Session creation cache unavailable. Using durable session storage.");
            return null;
        }
    }

    public async Task SetAsync(SessionStatusDto session, CancellationToken cancellationToken)
    {
        try
        {
            await connection.GetDatabase().StringSetAsync(Key(session.Id), JsonSerializer.Serialize(session), Retention)
                .WaitAsync(cancellationToken);
        }
        catch (RedisException exception)
        {
            logger.LogWarning(exception, "Could not cache the committed session creation response.");
        }
    }

    private static string Key(Guid id) => $"idempotency:session:create:v1:{id:N}";
}
