using System.Text.Json;
using DocumentAssistant.Application.Common.Interfaces;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace DocumentAssistant.Infrastructure.Caching;

/// <summary>
/// Redis-backed cache that is strictly optional: when Redis cannot be reached, reads report a miss and
/// writes and deletes do nothing, so callers carry on with the underlying services.
/// <para>
/// A skipped delete leaves the old entry in place until it expires. That is fine for the current
/// content-addressed keys; do not rely on <see cref="RemoveAsync"/> for anything that must not be stale.
/// </para>
/// </summary>
public sealed class RedisCacheService(
    Lazy<IConnectionMultiplexer> connection,
    ILogger<RedisCacheService> logger,
    TimeProvider timeProvider) : ICacheService
{
    /// <summary>How long Redis is left alone after a connection failure or timeout.</summary>
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>Minimum gap between two warnings, however many operations fail in between.</summary>
    internal static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private DateTimeOffset _skipUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _nextWarningAt = DateTimeOffset.MinValue;
    private bool _outageReported;

    public async Task<T?> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        var value = RedisValue.Null;
        await TryExecuteAsync("GET", async redis => value = await redis.GetDatabase().StringGetAsync(key));

        if (value.IsNullOrEmpty) return default;

        try
        {
            return JsonSerializer.Deserialize<T>(value.ToString());
        }
        catch (JsonException)
        {
            // The entry is truncated or was written in an older shape. Recomputing overwrites it.
            logger.LogWarning("Ignoring an unreadable cache entry of type {CacheType}", typeof(T).Name);
            return default;
        }
    }

    public async Task SetAsync<T>(string key, T value, TimeSpan expiry, CancellationToken cancellationToken = default)
    {
        // Serialized outside the guarded call: a value that cannot be serialized is a bug, not an outage.
        var payload = JsonSerializer.Serialize(value);
        await TryExecuteAsync("SET", redis => redis.GetDatabase().StringSetAsync(key, payload, expiry));
    }

    public Task RemoveAsync(string key, CancellationToken cancellationToken = default) =>
        TryExecuteAsync("DEL", redis => redis.GetDatabase().KeyDeleteAsync(key));

    public Task RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default) =>
        TryExecuteAsync("DEL by prefix", async redis =>
        {
            foreach (var endpoint in redis.GetEndPoints())
            {
                var server = redis.GetServer(endpoint);
                var keys = server.Keys(pattern: $"{prefix}*").ToArray();
                if (keys.Length > 0)
                {
                    await redis.GetDatabase().KeyDeleteAsync(keys);
                }
            }
        });

    private async Task TryExecuteAsync(string operation, Func<IConnectionMultiplexer, Task> command)
    {
        lock (_gate)
        {
            if (timeProvider.GetUtcNow() < _skipUntil) return;
        }

        IConnectionMultiplexer redis;
        try
        {
            redis = connection.Value;
        }
        catch (Exception ex)
        {
            // Only building the client happens here, so anything thrown is a Redis setup problem
            // (typically a malformed connection string).
            ReportFailure("connect", ex, pause: true);
            return;
        }

        try
        {
            await command(redis);
        }
        catch (Exception ex) when (ex is RedisException or RedisCommandException or TimeoutException)
        {
            // An error reply (quota exceeded, wrong type) comes back immediately and may only affect
            // one command, so it does not pause the cache. Not reaching the server does.
            ReportFailure(operation, ex, pause: ex is RedisConnectionException or TimeoutException);
            return;
        }

        ReportSuccess();
    }

    private void ReportFailure(string operation, Exception exception, bool pause)
    {
        lock (_gate)
        {
            var now = timeProvider.GetUtcNow();
            if (pause) _skipUntil = now + RetryDelay;

            if (now < _nextWarningAt) return;
            _nextWarningAt = now + WarningInterval;
            _outageReported = true;
        }

        // The exception object is deliberately not logged: StackExchange.Redis messages can carry the
        // endpoint, key names and configuration.
        logger.LogWarning(
            "Redis {RedisOperation} failed with {RedisError}; continuing without cache",
            operation,
            exception is RedisConnectionException connectionException
                ? $"{nameof(RedisConnectionException)} ({connectionException.FailureType})"
                : exception.GetType().Name);
    }

    private void ReportSuccess()
    {
        lock (_gate)
        {
            if (!_outageReported) return;
            _outageReported = false;
        }

        logger.LogInformation("Redis is responding again; caching resumed");
    }
}
