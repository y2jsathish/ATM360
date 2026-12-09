using Atm360.Monitoring;

namespace Atm360.EventProcessing;

/// <summary>One correlation rule. Rules run in order, each seeing the event as the previous rule left it. Rules keep their own state and are called from one thread.</summary>
public interface ICorrelationRule
{
    /// <summary>Returns the (possibly enriched) event. Rules may add derived events, which are published after it.</summary>
    AtmEvent Apply(AtmEvent e, List<AtmEvent> derived);

    void Expire(DateTimeOffset now);
}

/// <summary>Runs the rules. Events the pipeline produced about other events are never correlated again, which keeps summaries from creating more summaries.</summary>
public sealed class CorrelationEngine(IEnumerable<ICorrelationRule> rules, EventProcessingMetrics metrics)
{
    private readonly ICorrelationRule[] _rules = rules.ToArray();

    public static CorrelationEngine CreateDefault(EventProcessingOptions options, AtmEventFactory factory, EventProcessingMetrics metrics) =>
        new([new EpisodeRule(options), new CascadeRule(options, factory), new RecurrenceRule(options, factory)], metrics);

    public AtmEvent Correlate(AtmEvent e, List<AtmEvent> derived)
    {
        if (EventTypes.IsMeta(e.EventType))
        {
            return e;
        }

        var before = e.CorrelationKey;
        foreach (var rule in _rules)
        {
            e = rule.Apply(e, derived);
        }

        if (e.CorrelationKey is not null && e.CorrelationKey != before)
        {
            metrics.Correlated();
        }

        return e;
    }

    public void Expire(DateTimeOffset now)
    {
        foreach (var r in _rules)
        {
            r.Expire(now);
        }
    }
}

/// <summary>
/// Same-device episode: a fault event opens an episode, and every later event for that device within the gap (including the recovery) joins it.
/// An operator reading the journal sees "jam, retry, retry, recovered" as one story with one key.
/// </summary>
public sealed class EpisodeRule(EventProcessingOptions options) : ICorrelationRule
{
    private readonly Dictionary<(string Atm, string Device), (string Key, DateTimeOffset Last)> _open = [];

    public AtmEvent Apply(AtmEvent e, List<AtmEvent> derived)
    {
        if (e.DeviceId is null || e.CorrelationKey is not null)
        {
            return e;
        }

        var k = (e.AtmId, e.DeviceId);
        if (_open.TryGetValue(k, out var ep) && e.OccurredUtc - ep.Last <= options.EpisodeGap)
        {
            _open[k] = (ep.Key, e.OccurredUtc > ep.Last ? e.OccurredUtc : ep.Last);
            return e with { CorrelationKey = ep.Key };
        }

        if (e.Severity < SeverityLevel.Warning)
        {
            return e;
        }

        var key = "ep:" + e.DeviceId + ":" + e.EventId.ToString("N")[^12..];
        key = key.Length > 64 ? key[..64] : key;
        _open[k] = (key, e.OccurredUtc);
        return e with { CorrelationKey = key };
    }

    public void Expire(DateTimeOffset now)
    {
        List<(string, string)>? gone = null;
        foreach (var (k, v) in _open)
        {
            if (now - v.Last > options.EpisodeGap)
            {
                (gone ??= []).Add(k);
            }
        }

        if (gone is not null)
        {
            foreach (var k in gone)
            {
                _open.Remove(k);
            }
        }
    }
}

/// <summary>
/// ATM-wide cascade: when a second device raises a serious event shortly after the first, the second is treated as a consequence. It takes the
/// root's key, points at the root event, and one CascadeDetected event is published so an alert can say "dispenser fault, with downstream
/// effects" instead of paging for each symptom. This groups; it does not claim causation.
/// </summary>
public sealed class CascadeRule(EventProcessingOptions options, AtmEventFactory factory) : ICorrelationRule
{
    private readonly Dictionary<string, Cascade> _byAtm = new(StringComparer.Ordinal);

    public AtmEvent Apply(AtmEvent e, List<AtmEvent> derived)
    {
        if (e.DeviceId is null || e.Severity < options.CascadeFromSeverity)
        {
            return e;
        }

        if (_byAtm.TryGetValue(e.AtmId, out var c) && e.OccurredUtc - c.RootUtc <= options.CascadeWindow && e.OccurredUtc >= c.RootUtc)
        {
            if (e.DeviceId == c.RootDevice)
            {
                return e;
            }

            c.Devices.Add(e.DeviceId);
            var episode = e.CorrelationKey;
            var attrs = new Dictionary<string, string>(e.Attributes, StringComparer.OrdinalIgnoreCase);
            if (episode is not null)
            {
                attrs["episode"] = episode;
            }

            var enriched = e with { CorrelationKey = c.RootKey ?? e.CorrelationKey, RootEventId = c.RootEventId, Attributes = attrs };
            if (!c.Announced)
            {
                c.Announced = true;
                derived.Add(factory.Create(
                    e.AtmId,
                    EventClass.Agent,
                    EventTypes.CascadeDetected,
                    SeverityLevel.Major,
                    e.OccurredUtc,
                    c.RootDevice,
                    attributes:
                    [
                        Kv.P("root_device", c.RootDevice),
                        Kv.P("affected_devices", string.Join(',', c.Devices.Where(d => d != c.RootDevice))),
                        Kv.P("window_seconds", options.CascadeWindow.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)),
                    ],
                    correlationKey: c.RootKey) with
                { RootEventId = c.RootEventId });
            }

            return enriched;
        }

        _byAtm[e.AtmId] = new Cascade(e.EventId, e.DeviceId, e.CorrelationKey, e.OccurredUtc);
        return e;
    }

    public void Expire(DateTimeOffset now)
    {
        List<string>? gone = null;
        foreach (var (atm, c) in _byAtm)
        {
            if (now - c.RootUtc > options.CascadeWindow)
            {
                (gone ??= []).Add(atm);
            }
        }

        if (gone is not null)
        {
            foreach (var a in gone)
            {
                _byAtm.Remove(a);
            }
        }
    }

    private sealed class Cascade(Guid rootEventId, string rootDevice, string? rootKey, DateTimeOffset rootUtc)
    {
        public Guid RootEventId { get; } = rootEventId;

        public string RootDevice { get; } = rootDevice;

        public string? RootKey { get; } = rootKey;

        public DateTimeOffset RootUtc { get; } = rootUtc;

        public bool Announced { get; set; }

        public HashSet<string> Devices { get; } = [rootDevice];
    }
}

/// <summary>
/// Recurring fault: the same device raising the same kind of event at Minor or above several times within a window is flapping or failing
/// intermittently, which a single event never shows. One RecurringFault event is published per cooldown (the window), not per repeat.
/// </summary>
public sealed class RecurrenceRule(EventProcessingOptions options, AtmEventFactory factory) : ICorrelationRule
{
    private readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);

    public AtmEvent Apply(AtmEvent e, List<AtmEvent> derived)
    {
        if (e.DeviceId is null || e.Severity < options.RecurrenceFromSeverity)
        {
            return e;
        }

        var key = string.Join('|', e.AtmId, e.DeviceId, e.EventType, e.Attribute("condition") ?? string.Empty);
        if (!_states.TryGetValue(key, out var s))
        {
            _states[key] = s = new State();
        }

        s.Times.Enqueue(e.OccurredUtc);
        while (s.Times.Count > 0 && e.OccurredUtc - s.Times.Peek() > options.RecurrenceWindow)
        {
            s.Times.Dequeue();
        }

        if (s.Times.Count >= options.RecurrenceThreshold && (s.LastEmitted is null || e.OccurredUtc - s.LastEmitted > options.RecurrenceWindow))
        {
            s.LastEmitted = e.OccurredUtc;
            derived.Add(factory.Create(
                e.AtmId,
                EventClass.Agent,
                EventTypes.RecurringFault,
                SeverityLevel.Warning,
                e.OccurredUtc,
                e.DeviceId,
                e.DeviceClass,
                e.Vendor,
                attributes:
                [
                    Kv.P("original_type", e.EventType),
                    Kv.P("count", s.Times.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    Kv.P("window_minutes", options.RecurrenceWindow.TotalMinutes.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)),
                    Kv.P("condition", e.Attribute("condition") ?? string.Empty),
                ],
                correlationKey: e.CorrelationKey) with
            { RootEventId = e.EventId });
        }

        return e;
    }

    public void Expire(DateTimeOffset now)
    {
        List<string>? gone = null;
        foreach (var (k, s) in _states)
        {
            while (s.Times.Count > 0 && now - s.Times.Peek() > options.RecurrenceWindow)
            {
                s.Times.Dequeue();
            }

            if (s.Times.Count == 0 && (s.LastEmitted is null || now - s.LastEmitted > options.RecurrenceWindow))
            {
                (gone ??= []).Add(k);
            }
        }

        if (gone is not null)
        {
            foreach (var k in gone)
            {
                _states.Remove(k);
            }
        }
    }

    private sealed class State
    {
        public Queue<DateTimeOffset> Times { get; } = new();

        public DateTimeOffset? LastEmitted { get; set; }
    }
}
