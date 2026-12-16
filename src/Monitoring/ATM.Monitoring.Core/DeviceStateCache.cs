using Atm360.Devices;

namespace Atm360.Monitoring;

/// <summary>Everything known about one device right now. Immutable; replaced, never mutated.</summary>
public sealed record DeviceStateEntry
{
    public required DeviceDescriptor Descriptor { get; init; }

    public string DeviceId => Descriptor.DeviceId;

    public string AtmId => Descriptor.AtmId ?? Descriptor.DeviceId;

    public DeviceClass DeviceClass => Descriptor.DeviceClass;

    public DeviceStatusSnapshot? Status { get; init; }

    /// <summary>Conditions currently active, worst first. Includes Unreachable when the data is stale or the link is down.</summary>
    public IReadOnlyList<ConditionFinding> Findings { get; init; } = [];

    /// <summary>Null when there is nothing trustworthy to score: no status yet, unknown state, or stale.</summary>
    public HealthScore? Health { get; init; }

    public HealthState HealthState => Health?.State ?? HealthState.Unknown;

    public DeviceLinkState Link { get; init; }

    public bool IsStale { get; init; }

    /// <summary>When the last successful read was received (our clock).</summary>
    public DateTimeOffset? LastSuccessUtc { get; init; }

    public required DateTimeOffset RegisteredUtc { get; init; }

    public DateTimeOffset LastChangeUtc { get; init; }

    public int ConsecutiveFailures { get; init; }

    public string? LastError { get; init; }

    /// <summary>Increases on every replacement; lets consumers discard out-of-order deliveries.</summary>
    public long Version { get; init; }

    public bool Has(MonitoredCondition condition) => Findings.Any(f => f.Condition == condition);
}

public sealed record DeviceStateChange(
    DeviceStateEntry? Previous,
    DeviceStateEntry Current,
    DeviceChangeKinds Kinds,
    IReadOnlyList<MonitoredCondition> Raised,
    IReadOnlyList<MonitoredCondition> Cleared,
    DateTimeOffset AtUtc);

public interface IDeviceStateReader
{
    bool TryGet(string deviceId, out DeviceStateEntry entry);

    IReadOnlyList<DeviceStateEntry> GetAll();

    IReadOnlyList<DeviceStateEntry> GetByAtm(string atmId);

    IObservable<DeviceStateChange> Changes { get; }
}

/// <summary>
/// Current state of every monitored device. All mutation is serialised by one lock (volumes are tens of devices per agent);
/// observers are notified after the lock is released. Implements Phase 2 section 6.1 rules 1 and 5: older statuses never
/// overwrite newer ones, and a status past its maximum age is flagged stale and excluded from scoring.
/// </summary>
public sealed class DeviceStateCache(DeviceHealthCalculator health, Func<DeviceClass, TimeSpan> staleAfter, TimeProvider? time = null) : IDeviceStateReader
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DeviceStateEntry> _entries = new(StringComparer.Ordinal);
    private readonly Broadcaster<DeviceStateChange> _changes = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private long _outOfOrderIgnored;

    public IObservable<DeviceStateChange> Changes => _changes;

    /// <summary>Statuses discarded because a newer one was already stored (replay or late delivery).</summary>
    public long OutOfOrderIgnored => Interlocked.Read(ref _outOfOrderIgnored);

    public bool TryGet(string deviceId, out DeviceStateEntry entry)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(deviceId, out entry!);
        }
    }

    public IReadOnlyList<DeviceStateEntry> GetAll()
    {
        lock (_gate)
        {
            return [.. _entries.Values];
        }
    }

    public IReadOnlyList<DeviceStateEntry> GetByAtm(string atmId)
    {
        lock (_gate)
        {
            return [.. _entries.Values.Where(e => string.Equals(e.AtmId, atmId, StringComparison.Ordinal))];
        }
    }

    public DeviceStateEntry Register(DeviceDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var now = _time.GetUtcNow();
        DeviceStateChange change;
        lock (_gate)
        {
            if (_entries.ContainsKey(descriptor.DeviceId))
            {
                throw new InvalidOperationException($"Device '{descriptor.DeviceId}' is already registered.");
            }

            var entry = new DeviceStateEntry { Descriptor = descriptor, RegisteredUtc = now, LastChangeUtc = now, Link = DeviceLinkState.Connecting, Version = 1 };
            _entries[descriptor.DeviceId] = entry;
            change = new DeviceStateChange(null, entry, DeviceChangeKinds.Registered, [], [], now);
        }

        _changes.Publish(change);
        return change.Current;
    }

    public bool Remove(string deviceId)
    {
        var now = _time.GetUtcNow();
        DeviceStateChange change;
        lock (_gate)
        {
            if (!_entries.Remove(deviceId, out var removed))
            {
                return false;
            }

            change = new DeviceStateChange(removed, removed, DeviceChangeKinds.Removed, [], removed.Findings.Select(f => f.Condition).ToList(), now);
        }

        _changes.Publish(change);
        return true;
    }

    /// <summary>Stores a fresh status. Returns the change, or null when nothing observable changed or the status was older than the stored one.</summary>
    public DeviceStateChange? ApplyStatus(string deviceId, DeviceStatusSnapshot status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var now = _time.GetUtcNow();
        return Mutate(deviceId, now, current =>
        {
            if (current.Status is { } existing && status.ObservedUtc < existing.ObservedUtc)
            {
                Interlocked.Increment(ref _outOfOrderIgnored);
                return null;
            }

            return current with
            {
                Status = status,
                IsStale = false,
                Link = DeviceLinkState.Connected,
                LastSuccessUtc = now,
                ConsecutiveFailures = 0,
                LastError = null,
            };
        });
    }

    public DeviceStateChange? ApplyFailure(string deviceId, DeviceLinkState link, string error)
    {
        var now = _time.GetUtcNow();
        return Mutate(deviceId, now, current => current with { Link = link, ConsecutiveFailures = current.ConsecutiveFailures + 1, LastError = error });
    }

    public DeviceStateChange? SetLink(string deviceId, DeviceLinkState link)
    {
        var now = _time.GetUtcNow();
        return Mutate(deviceId, now, current => current.Link == link ? null : current with { Link = link });
    }

    /// <summary>Flags entries whose last success is older than their maximum age. Returns the changes made.</summary>
    public IReadOnlyList<DeviceStateChange> Sweep()
    {
        var now = _time.GetUtcNow();
        var ids = GetAll().Select(e => e.DeviceId).ToList();
        var changes = new List<DeviceStateChange>();
        foreach (var id in ids)
        {
            var change = Mutate(id, now, current =>
            {
                if (current.Status is null || current.LastSuccessUtc is not { } last)
                {
                    return null;
                }

                var stale = now - last > staleAfter(current.DeviceClass);
                return stale == current.IsStale ? null : current with { IsStale = stale };
            });
            if (change is not null)
            {
                changes.Add(change);
            }
        }

        return changes;
    }

    private DeviceStateChange? Mutate(string deviceId, DateTimeOffset now, Func<DeviceStateEntry, DeviceStateEntry?> update)
    {
        DeviceStateChange? change;
        lock (_gate)
        {
            if (!_entries.TryGetValue(deviceId, out var current))
            {
                return null;
            }

            var proposed = update(current);
            if (proposed is null)
            {
                return null;
            }

            var next = Rebuild(proposed);
            var kinds = Diff(current, next, out var raised, out var cleared);
            next = next with { Version = current.Version + 1, LastChangeUtc = kinds == DeviceChangeKinds.None ? current.LastChangeUtc : now };
            _entries[deviceId] = next;
            change = kinds == DeviceChangeKinds.None ? null : new DeviceStateChange(current, next, kinds, raised, cleared, now);
        }

        if (change is not null)
        {
            _changes.Publish(change);
        }

        return change;
    }

    /// <summary>Recomputes everything derived from the raw facts (status, link, staleness) so no mutator can leave them inconsistent.</summary>
    private DeviceStateEntry Rebuild(DeviceStateEntry e)
    {
        var findings = new List<ConditionFinding>();
        HealthScore? score = null;

        if (e.Status is { } status)
        {
            var evaluated = ConditionEvaluator.Evaluate(status);
            if (e.IsStale)
            {
                // Last known problems stay visible until fresh data says otherwise, but "online" is no longer confirmed and there is no score.
                findings.AddRange(evaluated.Where(f => f.Condition != MonitoredCondition.Online));
            }
            else
            {
                findings.AddRange(evaluated);
                score = health.Calculate(status, evaluated);
            }
        }

        if (e.IsStale)
        {
            findings.Add(new ConditionFinding(MonitoredCondition.Unreachable, SeverityLevel.Major, "Status is stale: no successful read within the allowed age"));
        }
        else if (e.Link == DeviceLinkState.Unreachable)
        {
            findings.Add(new ConditionFinding(MonitoredCondition.Unreachable, SeverityLevel.Major, $"Device is unreachable{(e.LastError is null ? string.Empty : ": " + e.LastError)}"));
        }

        if (e.Link == DeviceLinkState.Misconfigured)
        {
            findings.Add(new ConditionFinding(MonitoredCondition.Warning, SeverityLevel.Minor, $"Device is misconfigured for XFS{(e.LastError is null ? string.Empty : ": " + e.LastError)}"));
        }

        return e with { Findings = [.. findings.OrderByDescending(f => f.Severity).ThenBy(f => f.Condition)], Health = score };
    }

    private static DeviceChangeKinds Diff(DeviceStateEntry a, DeviceStateEntry b, out IReadOnlyList<MonitoredCondition> raised, out IReadOnlyList<MonitoredCondition> cleared)
    {
        var before = a.Findings.Select(f => f.Condition).ToHashSet();
        var after = b.Findings.Select(f => f.Condition).ToHashSet();
        raised = [.. after.Except(before).Order()];
        cleared = [.. before.Except(after).Order()];

        var kinds = DeviceChangeKinds.None;
        if (a.Status?.State != b.Status?.State)
        {
            kinds |= DeviceChangeKinds.State;
        }

        if (raised.Count > 0 || cleared.Count > 0)
        {
            kinds |= DeviceChangeKinds.Conditions;
        }

        if (a.HealthState != b.HealthState)
        {
            kinds |= DeviceChangeKinds.HealthBand;
        }

        if (a.Link != b.Link)
        {
            kinds |= DeviceChangeKinds.Link;
        }

        if (a.IsStale != b.IsStale)
        {
            kinds |= DeviceChangeKinds.Staleness;
        }

        if (CashUnitChanges(a, b).Count > 0)
        {
            kinds |= DeviceChangeKinds.CashUnits;
        }

        return kinds;
    }

    /// <summary>
    /// The cash-unit changes between two entries. Empty unless both sides carry a cash status whose units were read. A dispenser or recycler compares its CDM
    /// units; a cash acceptor (CIM) compares its logical units by logical number. CDM and CIM units are never compared with each other.
    /// </summary>
    public static IReadOnlyList<CashUnitChange> CashUnitChanges(DeviceStateEntry? a, DeviceStateEntry b)
    {
        if (a?.Status is CashAcceptorStatus { CashUnitsReported: true } ca && b.Status is CashAcceptorStatus { CashUnitsReported: true } cb)
        {
            return CashUnitComparer.Compare(
                CashUnitObservations.FromCim(a.Descriptor, ca.Vendor, ca.Units, ca.ObservedUtc),
                CashUnitObservations.FromCim(b.Descriptor, cb.Vendor, cb.Units, cb.ObservedUtc));
        }

        if (a?.Status is not CashDispenserStatus { UnitsReported: true } pa || b.Status is not CashDispenserStatus { UnitsReported: true } pb)
        {
            return [];
        }

        // the units of a dispenser or recycler come from the CDM cash-unit read
        const string cls = "CDM";
        return CashUnitComparer.Compare(
            CashUnitObservations.FromCdm(a.Descriptor, pa.Vendor, pa.Units, pa.ObservedUtc, cls),
            CashUnitObservations.FromCdm(b.Descriptor, pb.Vendor, pb.Units, pb.ObservedUtc, cls));
    }
}
