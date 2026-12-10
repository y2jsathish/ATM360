using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Atm360.Alerting.Engine;

/// <summary>
/// Unhealthy: the leader has stopped cycling, or its database cannot be reached. Degraded: notifications are stuck, some were abandoned in the last day,
/// or a fleet-wide silence is holding back ATM-offline alerts. A standby node is healthy.
/// </summary>
public sealed class AlertingHealthCheck(EngineStatus status, AlertStore store, IOptions<AlertingOptions> options, TimeProvider time) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var s = status.Snapshot();
        var now = time.GetUtcNow().UtcDateTime;
        var o = options.Value;
        var data = new Dictionary<string, object>
        {
            ["leader"] = s.IsLeader,
            ["eventsRead"] = s.EventsRead,
            ["alertsRaised"] = s.AlertsRaised,
            ["notificationsQueued"] = s.NotificationsQueued,
        };

        if (s.IsLeader && s.LastCycleUtc is { } last && now - last > TimeSpan.FromSeconds(Math.Max(60, o.SweepInterval.TotalSeconds * 4)))
        {
            return HealthCheckResult.Unhealthy($"The alert engine has not completed a cycle since {last:u}.", data: data);
        }

        if (s.LastError is not null && !s.IsLeader && s.LastCycleUtc is null)
        {
            return HealthCheckResult.Unhealthy($"The alert engine cannot run: {s.LastError}", data: data);
        }

        try
        {
            var (pending, oldest, dead) = await store.OutboxHealthAsync(now, cancellationToken);
            data["pendingNotifications"] = pending;
            data["deadNotifications24h"] = dead;
            if (oldest is { } age && age > TimeSpan.FromMinutes(10))
            {
                return HealthCheckResult.Degraded($"{pending} notifications are waiting; the oldest is overdue by {age.TotalMinutes:0} minutes.", data: data);
            }

            if (dead > 0)
            {
                return HealthCheckResult.Degraded($"{dead} notifications were abandoned in the last 24 hours. See alr.NotificationOutbox and the audit log.", data: data);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("The alerting database cannot be read: " + ex.Message, data: data);
        }

        return s.MassSilence ? HealthCheckResult.Degraded("A large share of ATMs is silent at once; ATM-offline alerts are held back.", data: data) : HealthCheckResult.Healthy(s.IsLeader ? "Leader." : "Standby.", data);
    }
}
