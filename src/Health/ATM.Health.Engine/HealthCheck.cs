using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Atm360.Health.Engine;

/// <summary>Unhealthy: the leader has stopped finishing cycles, or the service cannot run at all. A standby node is healthy. Fleet health itself is data, not this check's business.</summary>
public sealed class HealthScoringHealthCheck(HealthStatus status, IOptions<HealthScoringOptions> options, TimeProvider time) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var s = status.Snapshot();
        var now = time.GetUtcNow().UtcDateTime;
        var o = options.Value;
        var data = new Dictionary<string, object> { ["leader"] = s.IsLeader, ["atmsScored"] = s.AtmsScored, ["rowsWritten"] = s.RowsWritten, ["critical"] = s.Critical, ["degraded"] = s.Degraded, ["unknown"] = s.Unknown };
        if (s.IsLeader && s.LastCycleUtc is { } last && now - last > TimeSpan.FromSeconds(Math.Max(120, o.Interval.TotalSeconds * 4)))
        {
            return Task.FromResult(HealthCheckResult.Unhealthy($"Health scoring has not completed a cycle since {last:u}.", data: data));
        }

        if (s.LastError is not null && !s.IsLeader && s.LastCycleUtc is null)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy($"Health scoring cannot run: {s.LastError}", data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy(s.IsLeader ? "Leader." : "Standby.", data));
    }
}
