using Atm360.Monitoring;

namespace Atm360.EventProcessing;

/// <summary>
/// Collapses bursts of the same event. A device that is jammed or flapping can raise the same notification hundreds of times a second; storing
/// all of them buries the signal and fills the disk. The first event is always forwarded immediately (no added latency), repeats inside the
/// window are counted, and one EventsSuppressed summary records how many were hidden. Severity is part of the key, so an escalation is never
/// hidden behind an earlier, milder copy. Clocked by event time, so the behaviour is deterministic and replayable.
/// </summary>
public sealed class WindowDeduplicator(EventProcessingOptions options, AtmEventFactory factory)
{
    private readonly Dictionary<string, LinkedListNode<Entry>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();

    public int TrackedKeys => _map.Count;

    /// <summary>True when <paramref name="e"/> should continue down the pipeline. Summaries of earlier bursts are added to <paramref name="summaries"/>.</summary>
    public bool Admit(AtmEvent e, List<AtmEvent> summaries)
    {
        var key = KeyOf(e);
        var now = e.OccurredUtc;
        if (_map.TryGetValue(key, out var node))
        {
            var entry = node.Value;
            if (now - entry.LastSeen <= options.DedupWindow && now >= entry.LastSeen - options.DedupWindow)
            {
                entry.Suppressed++;
                if (now > entry.LastSeen)
                {
                    entry.LastSeen = now;
                }

                Touch(node);
                return false;
            }

            if (entry.Suppressed > 0)
            {
                summaries.Add(Summarise(entry));
            }

            entry.Reset(e, now);
            Touch(node);
            return true;
        }

        var fresh = new Entry(e, now);
        _map[key] = _lru.AddFirst(fresh);
        while (_map.Count > options.DedupCapacity)
        {
            var last = _lru.Last!;
            if (last.Value.Suppressed > 0)
            {
                summaries.Add(Summarise(last.Value));
            }

            _map.Remove(last.Value.Key);
            _lru.RemoveLast();
        }

        return true;
    }

    /// <summary>Flushes summaries for bursts that ended and forgets keys that have been quiet for a long while.</summary>
    public void Tick(DateTimeOffset now, List<AtmEvent> summaries)
    {
        List<string>? expired = null;
        foreach (var (key, node) in _map)
        {
            var entry = node.Value;
            var quiet = now - entry.LastSeen;
            if (entry.Suppressed > 0 && quiet > options.DedupWindow)
            {
                summaries.Add(Summarise(entry));
                entry.Suppressed = 0;
            }

            if (entry.Suppressed == 0 && quiet > options.DedupWindow * 5)
            {
                (expired ??= []).Add(key);
            }
        }

        if (expired is not null)
        {
            foreach (var k in expired)
            {
                _lru.Remove(_map[k]);
                _map.Remove(k);
            }
        }
    }

    private AtmEvent Summarise(Entry entry)
    {
        var t = entry.Template;
        var count = entry.Suppressed;
        var sev = count >= options.StormThreshold ? SeverityLevel.Warning : SeverityLevel.Info;
        var summary = factory.Create(
            t.AtmId,
            EventClass.Agent,
            EventTypes.EventsSuppressed,
            sev,
            entry.LastSeen,
            t.DeviceId,
            t.DeviceClass,
            t.Vendor,
            attributes:
            [
                Kv.P("original_type", t.EventType),
                Kv.P("suppressed_count", count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Kv.P("window_seconds", options.DedupWindow.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)),
            ],
            correlationKey: t.CorrelationKey);
        return summary;
    }

    private void Touch(LinkedListNode<Entry> node)
    {
        if (_lru.First != node)
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
        }
    }

    internal static string KeyOf(AtmEvent e) =>
        string.Join('|', e.AtmId, e.DeviceId ?? "-", (int)e.EventClass, e.EventType, e.RawEventId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-", (int)e.Severity);

    private sealed class Entry
    {
        public Entry(AtmEvent template, DateTimeOffset now)
        {
            Template = template;
            Key = KeyOf(template);
            LastSeen = now;
        }

        public string Key { get; }

        public AtmEvent Template { get; private set; }

        public DateTimeOffset LastSeen { get; set; }

        public int Suppressed { get; set; }

        public void Reset(AtmEvent template, DateTimeOffset now)
        {
            Template = template;
            LastSeen = now;
            Suppressed = 0;
        }
    }
}
