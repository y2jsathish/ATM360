using System.Globalization;
using Atm360.Api.Contracts;
using Atm360.Monitoring;

namespace Atm360.Agent.HostMonitor;

/// <summary>The condition names the agent raises about its own computer. They are the Condition of the alert rules in db/13_HostOperations.sql.</summary>
public static class HostConditions
{
    public const string CpuHigh = "CpuHigh";
    public const string MemoryLow = "MemoryLow";
    public const string DiskLow = "DiskLow";
    public const string DiskCritical = "DiskCritical";
    public const string ServiceStopped = "ServiceStopped";
    public const string ApplicationDown = "ApplicationDown";
    public const string XfsManagerMissing = "XfsManagerMissing";
    public const string NetworkDown = "NetworkDown";
    public const string PendingReboot = "PendingReboot";
    public const string FirmwareBelowBaseline = "FirmwareBelowBaseline";
    public const string RemoteManagementDown = "RemoteManagementDown";

    public static readonly IReadOnlyList<string> All =
    [
        CpuHigh, MemoryLow, DiskLow, DiskCritical, ServiceStopped, ApplicationDown, XfsManagerMissing, NetworkDown, PendingReboot, FirmwareBelowBaseline, RemoteManagementDown,
    ];
}

/// <summary>One condition judged on one snapshot. Only conditions the snapshot can speak to are judged; the rest are absent, never "good".</summary>
public sealed record ConditionResult(string Name, bool Bad, SeverityLevel Severity, string Detail);

/// <summary>Turns a snapshot into judgements. Pure: no clock, no state.</summary>
public static class HostConditionEvaluator
{
    public static IReadOnlyList<ConditionResult> Evaluate(HostSnapshotDto s, HostMonitorOptions o)
    {
        var r = new List<ConditionResult>();
        var inv = CultureInfo.InvariantCulture;

        if (s.Cpu is { } cpu)
        {
            r.Add(new(HostConditions.CpuHigh, cpu.Percent >= o.CpuHighPercent, SeverityLevel.Warning, string.Create(inv, $"CPU at {cpu.Percent:0}% (limit {o.CpuHighPercent:0}%).")));
        }

        if (s.Memory is { TotalMb: > 0 } mem)
        {
            var free = mem.AvailableMb * 100.0 / mem.TotalMb;
            r.Add(new(HostConditions.MemoryLow, free < o.MemoryLowPercent, SeverityLevel.Warning, string.Create(inv, $"{free:0}% memory available ({mem.AvailableMb} of {mem.TotalMb} MB).")));
        }

        if (s.Disks is { Count: > 0 } disks)
        {
            var critical = disks.Where(d => d.TotalMb > 0 && IsBelow(d, o.DiskCriticalPercent, o.DiskCriticalFreeMb)).ToList();
            var low = disks.Where(d => d.TotalMb > 0 && IsBelow(d, o.DiskLowPercent, o.DiskLowFreeMb) && !critical.Contains(d)).ToList();
            r.Add(new(HostConditions.DiskCritical, critical.Count > 0, SeverityLevel.Major, critical.Count > 0 ? DiskDetail(critical) : "All disks above the critical threshold."));
            r.Add(new(HostConditions.DiskLow, low.Count > 0, SeverityLevel.Minor, low.Count > 0 ? DiskDetail(low) : "All disks above the warning threshold."));
        }

        if (s.Services is { Count: > 0 } services)
        {
            var down = services.Where(x => x.State != "Running").Select(x => $"{x.Name} ({x.State})").ToList();
            r.Add(new(HostConditions.ServiceStopped, down.Count > 0, SeverityLevel.Major, down.Count > 0 ? Cut("Not running: " + string.Join(", ", down)) : "All monitored services are running."));
        }

        if (s.Applications is { Count: > 0 } apps)
        {
            var down = apps.Where(x => !x.Running).Select(x => x.Name).ToList();
            r.Add(new(HostConditions.ApplicationDown, down.Count > 0, SeverityLevel.Major, down.Count > 0 ? Cut("No process: " + string.Join(", ", down)) : "All monitored applications are running."));
        }

        if (s.XfsManager is { } xfs)
        {
            r.Add(new(HostConditions.XfsManagerMissing, !xfs.Installed, SeverityLevel.Major, xfs.Installed ? $"XFS manager {xfs.Version ?? "present"}." : Cut($"XFS manager not found at {xfs.Path}.")));
        }

        if (s.Network is { } net)
        {
            var up = net.Adapters.Count(a => a.Up);
            r.Add(new(HostConditions.NetworkDown, up == 0, SeverityLevel.Major, up == 0 ? (net.Adapters.Count == 0 ? "No network adapter found." : "Every network adapter is down.") : $"{up} of {net.Adapters.Count} adapters up."));
        }

        if (s.Os?.PendingReboot is { } pending)
        {
            r.Add(new(HostConditions.PendingReboot, pending, SeverityLevel.Warning, pending ? "Windows is waiting for a restart." : "No restart pending."));
        }

        if (o.RequireRemoteManagement && s.Amt is { } amt && !(amt.Present is null && amt.ManagementServiceRunning is null && amt.Provisioning is null or "Unknown"))
        {
            var problems = new List<string>();
            if (amt.Present == false)
            {
                problems.Add("Intel AMT is not enabled");
            }

            if (amt.Provisioning == "NotProvisioned")
            {
                problems.Add("not provisioned");
            }

            if (amt.ManagementServiceRunning == false)
            {
                problems.Add($"management service {o.AmtServiceName} is not running");
            }

            r.Add(new(HostConditions.RemoteManagementDown, problems.Count > 0, SeverityLevel.Minor, problems.Count > 0 ? Cut(string.Join("; ", problems) + ".") : "Remote management is available."));
        }

        var below = new List<string>();
        var judged = 0;
        foreach (var b in o.Baselines)
        {
            var have = VersionOf(s, b.Component);
            if (Versions.Compare(have, b.MinVersion) is not { } cmp)
            {
                continue;   // no version, or no number in it: cannot judge, which is not the same as fine
            }

            judged++;
            if (cmp < 0)
            {
                below.Add($"{b.Component} {have} (minimum {b.MinVersion})");
            }
        }

        if (judged > 0)
        {
            r.Add(new(HostConditions.FirmwareBelowBaseline, below.Count > 0, SeverityLevel.Minor, below.Count > 0 ? Cut("Below baseline: " + string.Join(", ", below)) : "All versions meet the baseline."));
        }

        return r;
    }

    private static bool IsBelow(DiskDto d, double percent, long mb) => d.FreeMb * 100.0 / d.TotalMb < percent || d.FreeMb < mb;

    private static string DiskDetail(List<DiskDto> d) =>
        Cut("Low space: " + string.Join(", ", d.Select(x => string.Create(CultureInfo.InvariantCulture, $"{x.Name} {x.FreeMb} MB free ({x.FreeMb * 100.0 / x.TotalMb:0}%)"))));

    /// <summary>The longest detail an event carries (the pipeline cuts attribute values at 200 characters).</summary>
    private static string Cut(string s) => s.Length <= 200 ? s : s[..197] + "...";

    public static string? VersionOf(HostSnapshotDto s, string component) => component.ToLowerInvariant() switch
    {
        "bios" => s.Bios?.Version,
        "amtfirmware" => s.Amt?.FirmwareVersion,
        "xfsmanager" => s.XfsManager?.Version,
        _ => s.Firmware?.FirstOrDefault(f => string.Equals(f.Component, component, StringComparison.OrdinalIgnoreCase))?.Version,
    };
}

public sealed record ConditionTransition(string Name, bool Raised, SeverityLevel Severity, string Detail);

/// <summary>
/// Remembers how long each condition has been bad or good and says when one changes state: it is raised after being bad continuously for its
/// raise delay and cleared after being good continuously for the clear delay. A condition the latest snapshot did not speak to keeps its state.
/// </summary>
public sealed class ConditionTracker(HostMonitorOptions options)
{
    private sealed class Entry
    {
        public DateTimeOffset? BadSince { get; set; }

        public DateTimeOffset? GoodSince { get; set; }

        public bool Raised { get; set; }
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public IReadOnlyList<string> Active => [.. _entries.Where(e => e.Value.Raised).Select(e => e.Key).Order(StringComparer.Ordinal)];

    public IReadOnlyList<ConditionTransition> Update(IEnumerable<ConditionResult> results, DateTimeOffset now)
    {
        var changes = new List<ConditionTransition>();
        foreach (var r in results)
        {
            if (!_entries.TryGetValue(r.Name, out var e))
            {
                _entries[r.Name] = e = new Entry();
            }

            if (r.Bad)
            {
                e.GoodSince = null;
                e.BadSince ??= now;
                if (!e.Raised && now - e.BadSince.Value >= RaiseAfter(r.Name))
                {
                    e.Raised = true;
                    changes.Add(new ConditionTransition(r.Name, true, r.Severity, r.Detail));
                }
            }
            else
            {
                e.BadSince = null;
                e.GoodSince ??= now;
                if (e.Raised && now - e.GoodSince.Value >= options.ClearAfter)
                {
                    e.Raised = false;
                    changes.Add(new ConditionTransition(r.Name, false, SeverityLevel.Info, r.Detail));
                }
            }
        }

        return changes;
    }

    private TimeSpan RaiseAfter(string name) => name switch
    {
        HostConditions.CpuHigh => options.CpuRaiseAfter,
        HostConditions.MemoryLow => options.MemoryRaiseAfter,
        HostConditions.DiskLow or HostConditions.DiskCritical => options.DiskRaiseAfter,
        HostConditions.ServiceStopped or HostConditions.ApplicationDown => options.ServiceRaiseAfter,
        HostConditions.NetworkDown => options.NetworkRaiseAfter,
        HostConditions.PendingReboot => options.PendingRebootAfter,
        HostConditions.RemoteManagementDown => options.RemoteManagementRaiseAfter,
        _ => TimeSpan.Zero,   // XFS manager missing and firmware below baseline are facts, not fluctuations
    };
}
