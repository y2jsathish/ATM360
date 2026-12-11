using System.Globalization;
using Atm360.Diagnostics;
using Atm360.Monitoring;

namespace Atm360.Agent;

/// <summary>
/// Read-only snapshots for the remote operations commands (Phase 17C). It reads what the agent already holds in memory: its own status, the device state cache and the
/// cash unit counts the cash reporter would send. It never calls a device. A device whose data is stale is shown as stale, not as healthy.
/// </summary>
public sealed class AgentSnapshotSource(IAgentStatusProvider status, IDeviceStateReader devices) : ISnapshotSource
{
    public Task<ReportSection> CaptureAsync(string kind, CancellationToken ct)
    {
        var section = kind switch
        {
            "health" => Health(),
            "hardware" => Hardware(),
            "cash" => Cash(),
            _ => new ReportSection(kind, [new("status", "Unknown snapshot kind.")]),
        };
        return Task.FromResult(section);
    }

    private ReportSection Health()
    {
        var s = status.GetStatus();
        return new ReportSection("ATM360 agent health",
        [
            new("agent", s.AgentId), new("version", s.Version), new("state", s.State), new("health", s.Health), new("started (UTC)", s.StartedUtc.ToString("u", CultureInfo.InvariantCulture)),
            new("uptime hours", (s.UptimeSeconds / 3600).ToString("0.0", CultureInfo.InvariantCulture)),
            new("devices", $"{s.Devices.Total} total, {s.Devices.Connected} connected, {s.Devices.Unreachable} unreachable, {s.Devices.Stale} stale"),
            new("event queue", $"{s.Events.QueueDepth} waiting, {s.Events.Dropped} dropped, {s.Events.JournalFailures} journal failures"),
            new("event processor running", s.Events.ProcessorRunning ? "yes" : "no"),
            new("XFS", s.Xfs is null ? "not available" : $"started={s.Xfs.Started}, open sessions={s.Xfs.OpenSessions}, failed calls={s.Xfs.CallsFailed}, watchdog trips={s.Xfs.WatchdogTrips}"),
        ]);
    }

    private ReportSection Hardware() => new("Hardware status", [], ["Device", "Class", "Link", "Health", "Stale", "Findings", "Last error"],
        [.. devices.GetAll().OrderBy(d => d.DeviceId, StringComparer.Ordinal).Select(d => (IReadOnlyList<string>)
            [d.DeviceId, d.DeviceClass.ToString(), d.Link.ToString(), d.HealthState.ToString(), d.IsStale ? "yes" : "no", string.Join(", ", d.Findings.Select(f => f.Condition.ToString())), d.LastError ?? string.Empty])]);

    private ReportSection Cash()
    {
        var units = CashLevelSource.Collect(devices.GetAll());
        return new ReportSection("Cash status (read only; counts as last read from the devices)", [], ["Device", "Unit", "Currency", "Face value", "Count", "Capacity", "Low at", "State"],
            [.. units.Select(u => (IReadOnlyList<string>)[u.LogicalName, u.UnitNumber.ToString(CultureInfo.InvariantCulture), u.Currency ?? "-", u.FaceValue.ToString(CultureInfo.InvariantCulture),
                u.Count.ToString(CultureInfo.InvariantCulture), u.Capacity.ToString(CultureInfo.InvariantCulture), u.LowThreshold.ToString(CultureInfo.InvariantCulture), u.CashState.ToString(CultureInfo.InvariantCulture)])]);
    }
}
