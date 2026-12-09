using Atm360.Devices;

namespace Atm360.Monitoring;

/// <summary>Supplies planned maintenance windows (Phase 2 MaintenanceWindow). The default says there are none.</summary>
public interface IMaintenanceWindowProvider
{
    bool IsInMaintenance(string atmId, DateTimeOffset at);
}

public sealed class NoMaintenanceWindows : IMaintenanceWindowProvider
{
    public bool IsInMaintenance(string atmId, DateTimeOffset at) => false;
}

public enum OperationalReasonCode
{
    AwaitingFirstStatus = 1,
    CriticalDeviceDown,
    CannotDispense,
    TamperActive,
    FraudSuspected,
    DeviceError,
    CashLowOrEmpty,
    DoorOrSafeOpen,
    WarningRaised,
    DeviceUnreachable,
    InMaintenanceWindow,
}

public sealed record OperationalReason(OperationalReasonCode Code, string? DeviceId, string Detail);

/// <summary>The ATM-level conclusion derived from its devices (Phase 2, section 6.1 rule 2).</summary>
public sealed record AtmOperationalSummary
{
    public required string AtmId { get; init; }

    public required OperationalState State { get; init; }

    public required IReadOnlyList<OperationalReason> Reasons { get; init; }

    /// <summary>
    /// True when the conclusion rests on data that is stale or from an unreachable device. Phase 2 rule 3: a silent ATM keeps its last
    /// known state, flagged, and is never shown as healthy.
    /// </summary>
    public bool IsStale { get; init; }

    /// <summary>True whenever a tamper is active, including during a maintenance window (tamper is always reported as critical).</summary>
    public bool TamperActive { get; init; }

    public required DateTimeOffset ComputedUtc { get; init; }

    public int DeviceCount { get; init; }
}

public sealed record AtmStateChange(AtmOperationalSummary? Previous, AtmOperationalSummary Current);

public sealed class AtmStateAggregator(MonitoringOptions options, IMaintenanceWindowProvider? maintenance = null)
{
    private readonly IMaintenanceWindowProvider _maintenance = maintenance ?? new NoMaintenanceWindows();

    public AtmOperationalSummary Compute(string atmId, IReadOnlyCollection<DeviceStateEntry> devices, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var reasons = new List<OperationalReason>();
        var critical = options.CriticalDeviceClasses;

        var reported = devices.Where(d => d.Status is not null).ToList();
        var stale = devices.Any(d => d.IsStale || d.Link == DeviceLinkState.Unreachable);
        var tamper = reported.Any(d => d.Has(MonitoredCondition.Tamper));
        var inMaintenance = _maintenance.IsInMaintenance(atmId, now);

        AtmOperationalSummary Result(OperationalState state) => new()
        {
            AtmId = atmId,
            State = state,
            Reasons = reasons,
            IsStale = stale,
            TamperActive = tamper,
            ComputedUtc = now,
            DeviceCount = devices.Count,
        };

        if (reported.Count == 0)
        {
            reasons.Add(new OperationalReason(OperationalReasonCode.AwaitingFirstStatus, null, "No device has reported yet"));
            return Result(OperationalState.Unknown);
        }

        // ---- Out of service ----
        foreach (var d in reported)
        {
            if (critical.Contains(d.DeviceClass) && d.Has(MonitoredCondition.OutOfService))
            {
                var detail = d.Findings.First(f => f.Condition == MonitoredCondition.OutOfService).Detail;
                reasons.Add(new OperationalReason(
                    d.Status is CashDispenserStatus && d.Status.State is DeviceState.Online or DeviceState.Busy ? OperationalReasonCode.CannotDispense : OperationalReasonCode.CriticalDeviceDown,
                    d.DeviceId, detail));
            }

            if (d.Has(MonitoredCondition.Tamper))
            {
                reasons.Add(new OperationalReason(OperationalReasonCode.TamperActive, d.DeviceId, "Tamper detected"));
            }

            if (d.Has(MonitoredCondition.FraudSuspected))
            {
                reasons.Add(new OperationalReason(OperationalReasonCode.FraudSuspected, d.DeviceId, "Fraud suspected"));
            }
        }

        var outOfServiceReasons = reasons.Count(r => r.Code is OperationalReasonCode.CriticalDeviceDown or OperationalReasonCode.CannotDispense or OperationalReasonCode.TamperActive);

        // ---- Degraded ----
        var degradedStart = reasons.Count;
        foreach (var d in reported)
        {
            var isCriticalDown = critical.Contains(d.DeviceClass) && d.Has(MonitoredCondition.OutOfService);
            if (!isCriticalDown && (d.Has(MonitoredCondition.HardwareError) || d.Has(MonitoredCondition.Offline) || d.Has(MonitoredCondition.MechanicalError) || d.Has(MonitoredCondition.OutOfService)))
            {
                reasons.Add(new OperationalReason(OperationalReasonCode.DeviceError, d.DeviceId, "Non-critical device in error"));
            }
            else if (isCriticalDown && d.Has(MonitoredCondition.MechanicalError))
            {
                reasons.Add(new OperationalReason(OperationalReasonCode.DeviceError, d.DeviceId, "Mechanical error"));
            }

            if (d.Has(MonitoredCondition.CashLow) || d.Has(MonitoredCondition.CashEmpty))
            {
                reasons.Add(new OperationalReason(OperationalReasonCode.CashLowOrEmpty, d.DeviceId, d.Has(MonitoredCondition.CashEmpty) ? "A cash unit is empty" : "A cash unit is low"));
            }

            if (d.Has(MonitoredCondition.DoorOpen) || d.Has(MonitoredCondition.SafeOpen))
            {
                reasons.Add(new OperationalReason(OperationalReasonCode.DoorOrSafeOpen, d.DeviceId, d.Has(MonitoredCondition.SafeOpen) ? "Safe door open" : "Door open"));
            }

            if (d.Has(MonitoredCondition.Warning) || d.Has(MonitoredCondition.PaperLow) || d.Has(MonitoredCondition.PaperOut))
            {
                reasons.Add(new OperationalReason(OperationalReasonCode.WarningRaised, d.DeviceId, "Warning raised"));
            }
        }

        foreach (var d in devices.Where(d => d.IsStale || d.Link == DeviceLinkState.Unreachable))
        {
            reasons.Add(new OperationalReason(OperationalReasonCode.DeviceUnreachable, d.DeviceId, "No fresh status"));
        }

        var degradedReasons = reasons.Count - degradedStart;

        // A critical device that has never reported means we cannot claim the ATM is fine.
        var awaiting = devices.Where(d => d.Status is null && critical.Contains(d.DeviceClass)).ToList();

        if (inMaintenance)
        {
            reasons.Add(new OperationalReason(OperationalReasonCode.InMaintenanceWindow, null, "Inside a planned maintenance window"));
            return Result(OperationalState.Maintenance);
        }

        if (outOfServiceReasons > 0)
        {
            return Result(OperationalState.OutOfService);
        }

        if (degradedReasons > 0)
        {
            return Result(OperationalState.Degraded);
        }

        if (awaiting.Count > 0)
        {
            foreach (var d in awaiting)
            {
                reasons.Add(new OperationalReason(OperationalReasonCode.AwaitingFirstStatus, d.DeviceId, "Critical device has not reported yet"));
            }

            return Result(OperationalState.Unknown);
        }

        return Result(OperationalState.InService);
    }
}

public interface IAtmStateReader
{
    bool TryGet(string atmId, out AtmOperationalSummary summary);

    IReadOnlyList<AtmOperationalSummary> GetAll();

    IObservable<AtmStateChange> Changes { get; }
}

/// <summary>Keeps the ATM-level summaries current: recomputed whenever a device changes, and on a timer so maintenance windows opening or closing are noticed.</summary>
public sealed class AtmStateTracker : IAtmStateReader, IDisposable
{
    private readonly DeviceStateCache _cache;
    private readonly AtmStateAggregator _aggregator;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, AtmOperationalSummary> _summaries = new(StringComparer.Ordinal);
    private readonly Broadcaster<AtmStateChange> _changes = new();
    private readonly IDisposable _subscription;

    public AtmStateTracker(DeviceStateCache cache, AtmStateAggregator aggregator, TimeProvider? time = null)
    {
        _cache = cache;
        _aggregator = aggregator;
        _time = time ?? TimeProvider.System;
        _subscription = cache.Changes.Subscribe(new Observer(this));
    }

    public IObservable<AtmStateChange> Changes => _changes;

    public bool TryGet(string atmId, out AtmOperationalSummary summary)
    {
        lock (_gate)
        {
            return _summaries.TryGetValue(atmId, out summary!);
        }
    }

    public IReadOnlyList<AtmOperationalSummary> GetAll()
    {
        lock (_gate)
        {
            return [.. _summaries.Values];
        }
    }

    public void RecomputeAll()
    {
        foreach (var atmId in _cache.GetAll().Select(e => e.AtmId).Distinct(StringComparer.Ordinal))
        {
            Recompute(atmId);
        }
    }

    public void Dispose() => _subscription.Dispose();

    private void Recompute(string atmId)
    {
        var devices = _cache.GetByAtm(atmId);
        AtmStateChange? change = null;
        lock (_gate)
        {
            if (devices.Count == 0)
            {
                if (_summaries.Remove(atmId, out var removed))
                {
                    change = new AtmStateChange(removed, removed with { State = OperationalState.Unknown, DeviceCount = 0 });
                }
            }
            else
            {
                var next = _aggregator.Compute(atmId, devices, _time.GetUtcNow());
                _summaries.TryGetValue(atmId, out var previous);
                _summaries[atmId] = next;
                if (previous is null || previous.State != next.State || previous.IsStale != next.IsStale || previous.TamperActive != next.TamperActive)
                {
                    change = new AtmStateChange(previous, next);
                }
            }
        }

        if (change is not null)
        {
            _changes.Publish(change);
        }
    }

    private sealed class Observer(AtmStateTracker owner) : IObserver<DeviceStateChange>
    {
        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(DeviceStateChange value) => owner.Recompute(value.Current.AtmId);
    }
}
