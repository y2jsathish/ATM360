using Microsoft.Extensions.Options;

namespace Atm360.StatusProjection;

public interface IDeviceStateCalculator
{
    DeviceStateResult Calculate(DeviceFact device, DateTime nowUtc);
}

public interface IATMStateCalculator
{
    AtmStateResult Calculate(AtmFacts facts);
}

/// <summary>
/// Device state machine. The stored XFS state, alarm and open conditions of one device are reduced to a verdict:
/// Failed (cannot do its job), Warning (working but flagged), Ok, or Unknown (never an invented "OK").
/// </summary>
public sealed class DeviceStateCalculator(IOptions<StatusProjectionOptions> options) : IDeviceStateCalculator
{
    // ref.DeviceState: 2 Offline, 3 PoweredOff, 4 NoDevice, 5 HardwareError, 8 FraudAttempt
    private static readonly HashSet<byte> FailedStates = [2, 3, 4, 5, 8];

    private static readonly string[] StateNames = ["Unknown", "Online", "Offline", "PoweredOff", "NoDevice", "HardwareError", "UserError", "Busy", "FraudAttempt", "PotentialFraud"];

    public static string StateName(byte state) => state < StateNames.Length ? StateNames[state] : "Unknown";

    public DeviceStateResult Calculate(DeviceFact d, DateTime nowUtc)
    {
        if (!d.HasStatus)
        {
            return new DeviceStateResult(DeviceVerdict.Unknown, false, "no status reported yet");
        }

        var stale = nowUtc - d.ObservedUtc!.Value > options.Value.DeviceStaleAfter;
        var open = d.Conditions.Where(c => !string.Equals(c, "Online", StringComparison.Ordinal)).ToList();

        if (FailedStates.Contains(d.State))
        {
            return new DeviceStateResult(DeviceVerdict.Failed, stale, StateName(d.State));
        }

        if (open.Contains("OutOfService") || open.Contains("FraudSuspected"))
        {
            return new DeviceStateResult(DeviceVerdict.Failed, stale, open.Contains("OutOfService") ? "OutOfService" : "FraudSuspected");
        }

        if (open.Count > 0)
        {
            return new DeviceStateResult(DeviceVerdict.Warning, stale, string.Join(", ", open.Order(StringComparer.Ordinal)));
        }

        if (d.State is 6 or 9 || d.Alarm is 2 or 4)
        {
            return new DeviceStateResult(DeviceVerdict.Warning, stale, d.State is 6 or 9 ? StateName(d.State) : "alarm raised");
        }

        return d.State is 1 or 7
            ? new DeviceStateResult(DeviceVerdict.Ok, stale, StateName(d.State))
            : new DeviceStateResult(DeviceVerdict.Unknown, stale, "state unknown");
    }
}

/// <summary>
/// ATM state machine. Connectivity comes from the heartbeat age alone. The operational state comes from the devices, the cash units, the active alerts and the
/// planned maintenance window, and is never changed by connectivity: a silent ATM keeps its last known state, flagged as stale (Phase 2, 6.1 rule 3).
/// </summary>
public sealed class AtmStateCalculator(IDeviceStateCalculator devices, IOptions<StatusProjectionOptions> options) : IATMStateCalculator
{
    private static readonly HashSet<byte> CannotDispense = [3, 6, 7];   // ref.CashState: Empty, Inoperative, Missing

    public AtmStateResult Calculate(AtmFacts f)
    {
        var o = options.Value;
        var conn = ConnectivityOf(f.LastHeartbeatUtc, f.NowUtc, o);
        var results = f.Devices.Select(d => (Device: d, Result: devices.Calculate(d, f.NowUtc))).ToList();
        var known = results.Where(r => r.Device.HasStatus).ToList();
        var stale = conn != Connectivity.Connected && conn != Connectivity.Unknown || known.Any(r => r.Result.IsStale);
        var contributors = new List<string>();

        string Finish(Operational state, string headline)
        {
            if (state is Operational.Unknown or Operational.InService && contributors.Count == 0)
            {
                return stale && state == Operational.InService ? headline + " [stale]" : headline;
            }

            var text = contributors.Count == 0 ? headline : headline + ": " + string.Join("; ", contributors);
            text = stale ? text + " [stale]" : text;
            return text.Length > 200 ? text[..200] : text;
        }

        // 1. Tamper and fraud are always reported, even inside a maintenance window.
        var tampered = known.Where(r => r.Device.TamperActive == true || r.Device.Conditions.Contains("Tamper") || r.Device.State == 8 || r.Device.Conditions.Contains("FraudSuspected")).ToList();
        if (tampered.Count > 0)
        {
            contributors.AddRange(tampered.Select(r => r.Device.LogicalName));
            return new AtmStateResult(conn, Operational.OutOfService, Finish(Operational.OutOfService, "TamperActive"), stale, contributors);
        }

        // 2. Planned maintenance.
        if (f.InMaintenance)
        {
            return new AtmStateResult(conn, Operational.Maintenance, "Maintenance window", stale, []);
        }

        // 3. Nothing known about the devices: use what the agent concluded, if anything.
        if (known.Count == 0)
        {
            return f.AgentReported is { } r0 && r0 != Operational.Unknown
                ? new AtmStateResult(conn, r0, string.IsNullOrEmpty(f.AgentReportedReason) ? null : f.AgentReportedReason, stale, [])
                : new AtmStateResult(conn, Operational.Unknown, "No device has reported yet", stale, []);
        }

        var critical = o.CriticalDeviceClasses.ToHashSet();
        var criticalFailed = known.Where(r => critical.Contains(r.Device.DeviceClass) && r.Result.Verdict == DeviceVerdict.Failed).Select(r => r.Device.DeviceId).ToHashSet();
        foreach (var r in known.Where(r => criticalFailed.Contains(r.Device.DeviceId)))
        {
            contributors.Add($"{r.Device.LogicalName} {r.Result.Reason}");
        }

        // cash units that cannot dispense count as a failure of their (critical) dispenser or recycler
        foreach (var g in f.Cash.Where(c => c.CassetteType is 1 or 2).GroupBy(c => c.DeviceId))
        {
            var dev = known.FirstOrDefault(r => r.Device.DeviceId == g.Key).Device ?? f.Devices.FirstOrDefault(d => d.DeviceId == g.Key);
            if (dev is not null && critical.Contains(dev.DeviceClass) && g.All(c => CannotDispense.Contains(c.CashState)) && criticalFailed.Add(dev.DeviceId))
            {
                contributors.Add($"{dev.LogicalName} cannot dispense (no usable cash)");
            }
        }

        if (criticalFailed.Count > 0)
        {
            var oos = o.Policy == CriticalDevicePolicy.AnyFailureIsOutOfService || criticalFailed.Count >= o.OutOfServiceAtCriticalFailures;
            var state = oos ? Operational.OutOfService : Operational.Degraded;
            return new AtmStateResult(conn, state, Finish(state, oos ? "CriticalDevicesDown" : "CriticalDeviceDown"), stale, contributors);
        }

        // 4. Non-critical failures, warnings and serious alerts degrade the ATM.
        foreach (var r in known.Where(r => r.Result.Verdict is DeviceVerdict.Failed or DeviceVerdict.Warning))
        {
            contributors.Add($"{r.Device.LogicalName} {r.Result.Reason}");
        }

        var alertsDegrade = f.Alerts is { } a && a.MaxSeverity >= o.DegradedAlertSeverity;
        if (alertsDegrade)
        {
            contributors.Add($"{f.Alerts!.Count} active alert(s), highest severity {f.Alerts.MaxSeverity}");
        }

        if (contributors.Count > 0)
        {
            return new AtmStateResult(conn, Operational.Degraded, Finish(Operational.Degraded, "Degraded"), stale, contributors);
        }

        // 5. Every known device is fine.
        return known.Any(r => r.Result.Verdict == DeviceVerdict.Ok)
            ? new AtmStateResult(conn, Operational.InService, stale ? "InService [stale]" : null, stale, [])
            : new AtmStateResult(conn, Operational.Unknown, "Device states are unknown", stale, []);
    }

    public static Connectivity ConnectivityOf(DateTime? lastHeartbeatUtc, DateTime nowUtc, StatusProjectionOptions o)
    {
        if (lastHeartbeatUtc is not { } last)
        {
            return Connectivity.Unknown;
        }

        var age = nowUtc - last;
        return age <= o.SilentAfter ? Connectivity.Connected : age <= o.DisconnectedAfter ? Connectivity.Silent : Connectivity.Disconnected;
    }
}
