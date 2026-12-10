using System.Security.Cryptography;
using System.Text;
using Atm360.Api.Contracts;
using Atm360.Devices;
using Atm360.EventProcessing;
using Atm360.Monitoring;

namespace Atm360.XfsSimulator;

public interface ISimClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemSimClock : ISimClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

/// <summary>A clock the test or scenario advances, so a ten-minute scenario runs in milliseconds and is reproducible.</summary>
public sealed class ManualClock(DateTimeOffset start) : ISimClock
{
    public DateTimeOffset UtcNow { get; private set; } = start;

    public void Advance(TimeSpan by) => UtcNow += by;
}

/// <summary>A device status the simulator builds for the real <see cref="AtmStateAggregator"/>. Only the base fields are needed there.</summary>
internal sealed record SimStatus : DeviceStatusSnapshot;

/// <summary>
/// One simulated ATM. It holds device state, applies faults, and produces what a real agent would send: ConditionRaised and ConditionCleared,
/// LinkChanged, DeviceStatusChanged and AtmStateChanged events (same names, classes, severities and attributes as the agent's mapper),
/// heartbeats and cash reports. The ATM-level state is computed by the agent's own <see cref="AtmStateAggregator"/>, not a copy of its rules.
/// </summary>
public sealed class SimAtm
{
    private static readonly AtmStateAggregator Aggregator = new(new MonitoringOptions());
    private readonly ISimClock _clock;
    private readonly List<IngestEventDto> _pending = [];
    private readonly int _seed;
    private long _sequence;
    private long _heartbeat;
    private readonly Guid _session;

    public SimAtm(string terminalId, string region, VendorType vendor, IEnumerable<SimDevice> devices, ISimClock clock, int seed = 1)
    {
        TerminalId = terminalId;
        Region = region;
        Vendor = vendor;
        Devices = [.. devices];
        _clock = clock;
        _seed = seed;
        _session = DeterministicGuid("session", 0);
        StartedUtc = clock.UtcNow;
        Operational = Compute().State;
    }

    public string TerminalId { get; }

    public string Region { get; }

    public VendorType Vendor { get; }

    public IReadOnlyList<SimDevice> Devices { get; }

    public DateTimeOffset StartedUtc { get; }

    public bool PoweredOff { get; private set; }

    public bool NetworkDown { get; private set; }

    public OperationalState Operational { get; private set; }

    public long EventsProduced => _sequence;

    public int PendingCount
    {
        get
        {
            lock (_pending)
            {
                return _pending.Count;
            }
        }
    }

    public IReadOnlySet<SimFault> ActiveFaults => Devices.SelectMany(d => d.Faults).Concat(_hostFaults).ToHashSet();

    private readonly HashSet<SimFault> _hostFaults = [];

    // ------------------------------------------------------------------------------------------------------ faults

    public void Inject(SimFault fault, DeviceClass? target = null)
    {
        var effect = FaultEffects.For(fault);
        lock (_pending)
        {
            switch (effect.Scope)
            {
                case FaultScope.Network:
                    NetworkDown = true;
                    _hostFaults.Add(fault);
                    return;
                case FaultScope.Host:
                    PoweredOff = true;
                    _hostFaults.Add(fault);
                    return;
                case FaultScope.AllDevices:
                    Change(Devices.Where(d => d.Monitored).ToList(), d => { d.Link = DeviceLinkState.Unreachable; d.Faults.Add(fault); });
                    _hostFaults.Add(fault);
                    return;
            }

            var cls = target ?? effect.Target!.Value;
            var cls2 = cls == DeviceClass.CashDispenser ? DeviceClass.CashRecycler : cls;
            var devices = Devices.Where(d => d.Monitored && (d.Class == cls || d.Class == cls2)).ToList();
            if (devices.Count == 0)
            {
                throw new InvalidOperationException($"{TerminalId} has no {cls} to apply {fault} to.");
            }

            Change(devices.Take(1).ToList(), d =>
            {
                ApplyCashEffect(d, fault, inject: true);
                d.Faults.Add(fault);
                if (effect.DeviceState is { } s)
                {
                    d.State = s;
                }
            });
        }
    }

    public void Clear(SimFault fault)
    {
        var effect = FaultEffects.For(fault);
        lock (_pending)
        {
            switch (effect.Scope)
            {
                case FaultScope.Network:
                    NetworkDown = false;
                    _hostFaults.Remove(fault);
                    return;
                case FaultScope.Host:
                    PoweredOff = false;
                    _hostFaults.Remove(fault);
                    Recompute();
                    return;
                case FaultScope.AllDevices:
                    Change(Devices.Where(d => d.Faults.Contains(fault)).ToList(), d => { d.Link = DeviceLinkState.Connected; d.Faults.Remove(fault); });
                    _hostFaults.Remove(fault);
                    return;
            }

            Change(Devices.Where(d => d.Faults.Contains(fault)).ToList(), d =>
            {
                ApplyCashEffect(d, fault, inject: false);
                d.Faults.Remove(fault);
                if (effect.DeviceState is not null && !d.Faults.Any(f => FaultEffects.For(f).DeviceState is not null))
                {
                    d.State = DeviceState.Online;
                }
            });
        }
    }

    /// <summary>Dispenses notes from a device's first usable cassette. Cassette state drives the cash conditions, so a busy ATM runs itself empty.</summary>
    public int Dispense(int notes, string? deviceId = null)
    {
        lock (_pending)
        {
            var d = Devices.First(x => x.Cassettes.Count > 0 && (deviceId is null || x.DeviceId == deviceId));
            var taken = 0;
            Change([d], dev =>
            {
                foreach (var c in dev.Cassettes.Where(c => !c.Removed && c.Type is CassetteType.Dispense or CassetteType.Recycle))
                {
                    var n = Math.Min(c.Count, notes - taken);
                    c.Count -= n;
                    taken += n;
                    if (taken >= notes)
                    {
                        break;
                    }
                }

                SyncCash(dev);
            });
            return taken;
        }
    }

    /// <summary>Refills every cassette to the given fraction of capacity and puts removed cassettes back.</summary>
    public void Replenish(double fraction = 0.8)
    {
        lock (_pending)
        {
            Change(Devices.Where(d => d.Cassettes.Count > 0).ToList(), d =>
            {
                foreach (var c in d.Cassettes)
                {
                    c.Removed = false;
                    c.Count = (int)(c.Capacity * fraction);
                }

                SyncCash(d);
            });
        }
    }

    private static void ApplyCashEffect(SimDevice d, SimFault fault, bool inject)
    {
        if (d.Cassettes.Count == 0 || fault is not (SimFault.CashLow or SimFault.CashEmpty or SimFault.CassetteRemoved))
        {
            return;
        }

        var c = d.Cassettes.FirstOrDefault(x => x.Type is CassetteType.Dispense or CassetteType.Recycle) ?? d.Cassettes[0];
        if (inject)
        {
            switch (fault)
            {
                case SimFault.CashLow:
                    c.Count = c.LowThreshold;
                    break;
                case SimFault.CashEmpty:
                    c.Count = 0;
                    break;
                default:
                    c.Removed = true;
                    break;
            }
        }
        else
        {
            c.Removed = false;
            c.Count = (int)(c.Capacity * 0.8);
        }

        SyncCash(d);
    }

    /// <summary>Makes the cash faults of a device agree with its cassettes. Run inside <see cref="Change"/> so the events are produced.</summary>
    private static void SyncCash(SimDevice d)
    {
        if (d.Cassettes.Count == 0)
        {
            return;
        }

        void Set(SimFault f, bool on)
        {
            if (on)
            {
                d.Faults.Add(f);
            }
            else
            {
                d.Faults.Remove(f);
            }
        }

        var usable = d.Cassettes.Where(c => c.Type is CassetteType.Dispense or CassetteType.Recycle).ToList();
        Set(SimFault.CashEmpty, usable.Any(c => !c.Removed && c.State == CashState.Empty));
        Set(SimFault.CashLow, usable.Any(c => !c.Removed && c.State == CashState.Low));
        Set(SimFault.CassetteRemoved, d.Cassettes.Any(c => c.Removed));
    }

    // ------------------------------------------------------------------------------------------------------ events

    private void Change(IReadOnlyList<SimDevice> devices, Action<SimDevice> mutate)
    {
        foreach (var d in devices)
        {
            var before = Findings(d).ToDictionary(f => f.Condition);
            var stateBefore = d.State;
            var linkBefore = d.Link;
            mutate(d);
            if (d.Cassettes.Count > 0)
            {
                SyncCash(d);
            }

            var after = Findings(d).ToDictionary(f => f.Condition);
            if (d.Link != linkBefore)
            {
                Emit(EventTypes.LinkChanged, d.Link == DeviceLinkState.Connected ? SeverityLevel.Info : SeverityLevel.Major, d, null, ("previous", linkBefore.ToString()), ("current", d.Link.ToString()), ("link", d.Link.ToString()));
            }

            foreach (var f in after.Values.Where(f => !before.ContainsKey(f.Condition)))
            {
                Emit(EventTypes.ConditionRaised, f.Severity, d, d.State, ("condition", f.Condition.ToString()), ("detail", f.Detail));
            }

            foreach (var c in before.Keys.Where(c => !after.ContainsKey(c)))
            {
                Emit(EventTypes.ConditionCleared, SeverityLevel.Info, d, d.State, ("condition", c.ToString()));
            }

            if (d.State != stateBefore && before.Keys.ToHashSet().SetEquals(after.Keys))
            {
                Emit(EventTypes.DeviceStatusChanged, SeverityLevel.Info, d, d.State);
            }
        }

        Recompute();
    }

    private void Recompute()
    {
        var now = Compute();
        if (now.State == Operational)
        {
            return;
        }

        var previous = Operational;
        Operational = now.State;
        var severity = now.State switch
        {
            OperationalState.OutOfService => SeverityLevel.Critical,
            OperationalState.Degraded => SeverityLevel.Warning,
            _ => SeverityLevel.Info,
        };
        var attrs = new List<(string, string)> { ("previous", previous.ToString()), ("current", now.State.ToString()), ("stale", now.IsStale ? "true" : "false") };
        if (now.Reasons.Count > 0)
        {
            attrs.Add(("reason", now.Reasons[0].Code.ToString()));
            attrs.Add(("detail", now.Reasons[0].Detail));
        }

        Emit(EventTypes.AtmStateChanged, severity, null, null, [.. attrs]);
    }

    private AtmOperationalSummary Compute()
    {
        var entries = Devices.Where(d => d.Monitored).Select(d =>
        {
            var findings = Findings(d);
            var unreachable = d.Link == DeviceLinkState.Unreachable;
            return new DeviceStateEntry
            {
                Descriptor = new DeviceDescriptor { DeviceId = d.DeviceId, AtmId = TerminalId, DeviceClass = d.Class, LogicalName = d.DeviceId, Vendor = Vendor },
                Status = new SimStatus { DeviceClass = d.Class, State = d.State, Vendor = Vendor, ObservedUtc = _clock.UtcNow },
                Findings = findings,
                Link = d.Link,
                IsStale = unreachable,
                RegisteredUtc = StartedUtc,
                LastChangeUtc = _clock.UtcNow,
            };
        }).ToList();
        return Aggregator.Compute(TerminalId, entries, _clock.UtcNow);
    }

    /// <summary>The conditions a device is in, from the agent's own evaluator. Online is not a fault and is left out (the server ignores it too); an unreachable link adds Unreachable.</summary>
    private IReadOnlyList<ConditionFinding> Findings(SimDevice d)
    {
        var signals = d.Faults.Select(FaultEffects.For).Where(e => e.Signal is not null).Select(e => e.Signal!.Value).Distinct().ToList();
        var status = new SimStatus { DeviceClass = d.Class, State = d.State, Vendor = Vendor, ObservedUtc = _clock.UtcNow, Signals = signals };
        var findings = ConditionEvaluator.Evaluate(status).Where(f => f.Condition != MonitoredCondition.Online).ToList();
        if (d.Link == DeviceLinkState.Unreachable)
        {
            findings.Add(new ConditionFinding(MonitoredCondition.Unreachable, SeverityLevel.Major, "XFS manager unavailable"));
        }

        return findings;
    }

    private void Emit(string type, SeverityLevel severity, SimDevice? device, DeviceState? state, params (string Key, string Value)[] attributes)
    {
        _sequence++;
        var e = new IngestEventDto
        {
            EventId = DeterministicGuid("event", _sequence),
            Sequence = _sequence,
            OccurredUtc = _clock.UtcNow,
            DeviceId = device?.DeviceId,
            DeviceClass = device?.Class.ToString(),
            EventClass = (int)EventClass.Agent,
            EventType = type,
            Severity = (int)severity + 1,
            DeviceState = state is null ? null : (int)state.Value,
            Attributes = attributes.Length == 0 ? null : attributes.ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal),
        };
        lock (_pending)
        {
            _pending.Add(e);
        }
    }

    private Guid DeterministicGuid(string kind, long n)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{_seed}|{TerminalId}|{kind}|{n}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    // ------------------------------------------------------------------------------------------------------ wire

    /// <summary>Takes up to <paramref name="max"/> events to send. Returns nothing while the ATM is off or its network is down: the events wait in the buffer, like the agent's outbox.</summary>
    public IReadOnlyList<IngestEventDto> TakeBatch(int max, out bool replay)
    {
        replay = false;
        lock (_pending)
        {
            if (PoweredOff || NetworkDown || _pending.Count == 0)
            {
                return [];
            }

            var batch = _pending.Take(max).ToList();
            replay = _clock.UtcNow - batch[0].OccurredUtc > TimeSpan.FromSeconds(30);
            if (replay)
            {
                foreach (var e in batch)
                {
                    e.IsReplay = true;
                }
            }

            return batch;
        }
    }

    public void Acknowledge(int count)
    {
        lock (_pending)
        {
            _pending.RemoveRange(0, Math.Min(count, _pending.Count));
        }
    }

    public HeartbeatRequest? NextHeartbeat()
    {
        if (PoweredOff || NetworkDown)
        {
            return null;
        }

        return new HeartbeatRequest
        {
            TerminalId = TerminalId,
            Sequence = ++_heartbeat,
            SessionId = _session,
            UptimeSeconds = (long)(_clock.UtcNow - StartedUtc).TotalSeconds,
            BufferedEventCount = PendingCount,
            ClockOffsetMs = 0,
        };
    }

    public CashLevelReportRequest? CashReport()
    {
        if (PoweredOff || NetworkDown)
        {
            return null;
        }

        var units = Devices.Where(d => d.Cassettes.Count > 0).SelectMany(d => d.Cassettes.Select(c => new CashUnitReportDto(
            (int)d.Class, d.DeviceId, c.Number, (int)c.Type, c.Currency, c.FaceValue, c.Count, c.Capacity, c.LowThreshold, c.HighThreshold, (int)c.State))).ToList();
        return units.Count == 0 ? null : new CashLevelReportRequest { TerminalId = TerminalId, ObservedUtc = _clock.UtcNow, Units = units };
    }

    /// <summary>The condition names a correct server should hold for each device after the pending events are delivered.</summary>
    public IReadOnlyDictionary<string, IReadOnlyCollection<string>> ExpectedConditions() =>
        Devices.Where(d => d.Monitored).ToDictionary(d => d.DeviceId, d => (IReadOnlyCollection<string>)[.. Findings(d).Select(f => f.Condition.ToString()).Order(StringComparer.Ordinal)]);
}
