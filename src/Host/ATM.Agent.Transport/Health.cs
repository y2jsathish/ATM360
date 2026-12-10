using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Atm360.Agent.Transport;

/// <summary>
/// Can this ATM report? An outage between the ATM and the data centre is Degraded, not Unhealthy: the agent keeps monitoring and journalling and
/// catches up later. Unhealthy means a person has to act: the server refuses the certificate or the terminal, or the certificate cannot be used.
/// </summary>
public sealed class TransportHealthCheck(ITransportStatus status, IOptions<TransportOptions> options, TimeProvider time) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var o = options.Value;
        var s = status.Snapshot();
        var data = new Dictionary<string, object>
        {
            ["state"] = s.State.ToString(),
            ["backlog"] = s.Backlog,
            ["acknowledged_sequence"] = s.AcknowledgedSequence,
            ["consecutive_failures"] = s.ConsecutiveFailures,
            ["lost_total"] = s.Lost,
        };
        if (s.LastSuccessUtc is { } ok)
        {
            data["last_success_utc"] = ok.ToString("o");
        }

        HealthCheckResult R(HealthStatus st, string msg) => new(st, msg, data: data);
        if (s.State == TransportState.CertificateProblem)
        {
            return Task.FromResult(R(HealthStatus.Unhealthy, "The client certificate cannot be used: " + (s.LastError ?? "unknown problem")));
        }

        if (s.State == TransportState.Refused)
        {
            return Task.FromResult(R(HealthStatus.Unhealthy, "The server refuses this agent: " + (s.LastError ?? "unknown reason")));
        }

        var now = time.GetUtcNow();
        var problems = new List<string>();
        if (s.Backlog > 0 && now - (s.LastSuccessUtc ?? DateTimeOffset.MinValue) > o.DegradedAfter && s.ConsecutiveFailures > 0)
        {
            problems.Add($"{s.Backlog} events are waiting and nothing has been delivered recently ({s.LastError})");
        }

        if (s.Lost > 0)
        {
            problems.Add($"{s.Lost} events were removed from the journal before they could be sent");
        }

        if (s.CertificateExpiresUtc is { } exp && exp - now < o.CertificateWarnBefore)
        {
            problems.Add($"the client certificate expires on {exp:yyyy-MM-dd}");
        }

        return Task.FromResult(problems.Count == 0
            ? R(HealthStatus.Healthy, s.Backlog == 0 ? "All events are delivered." : $"{s.Backlog} events are waiting to be sent.")
            : R(HealthStatus.Degraded, string.Join("; ", problems)));
    }
}
