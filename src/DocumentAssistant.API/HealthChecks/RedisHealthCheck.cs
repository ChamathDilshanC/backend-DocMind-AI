using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace DocumentAssistant.API.HealthChecks;

/// <summary>
/// Redis is an optional cache, so losing it reports <see cref="HealthStatus.Degraded"/> (HTTP 200)
/// rather than Unhealthy. The exception is not attached to the result, which would put the endpoint
/// into the logs on every ping.
/// </summary>
public class RedisHealthCheck(Lazy<IConnectionMultiplexer> connection) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await connection.Value.GetDatabase().PingAsync().WaitAsync(cancellationToken);
            return HealthCheckResult.Healthy("Reachable");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Degraded("Redis unreachable, running without cache");
        }
    }
}
