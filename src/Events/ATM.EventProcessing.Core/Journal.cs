using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Atm360.Devices;
using Atm360.Monitoring;
using Microsoft.Extensions.Logging;

namespace Atm360.EventProcessing;

/// <summary>One page of journal events plus whether the requested start had already been trimmed away.</summary>
public sealed record JournalPage(IReadOnlyList<AtmEvent> Events, bool HasGap, long FirstAvailableSequence, long LastSequence);

/// <summary>
/// The ordered, durable record of accepted events. Append assigns the gap-free sequence; everything downstream (bus, replay, the SQL writer in a
/// later phase) is keyed on it. Reads are by sequence, so a consumer only has to remember the last sequence it handled.
/// </summary>
public interface IEventJournal : IDisposable
{
    long LastSequence { get; }

    long FirstSequence { get; }

    /// <summary>Stores the event, assigns its sequence, and returns the stamped copy. Throws if the event cannot be stored.</summary>
    AtmEvent Append(AtmEvent e);

    /// <summary>Events with sequence greater than <paramref name="afterSequence"/>, ascending, at most <paramref name="max"/>.</summary>
    JournalPage Read(long afterSequence, int max);

    void ApplyRetention(DateTimeOffset now);

    void Flush();
}

/// <summary>Bounded in-memory journal. Loses everything on restart (sequence restarts at 1), so it is the default for tests and for agents that forward events elsewhere.</summary>
public sealed class InMemoryEventJournal(int capacity = 50_000) : IEventJournal
{
    private readonly object _gate = new();
    private List<AtmEvent> _events = [];
    private long _first = 1;
    private long _last;

    public long LastSequence
    {
        get
        {
            lock (_gate)
            {
                return _last;
            }
        }
    }

    public long FirstSequence
    {
        get
        {
            lock (_gate)
            {
                return _events.Count == 0 ? _last + 1 : _first;
            }
        }
    }

    public AtmEvent Append(AtmEvent e)
    {
        lock (_gate)
        {
            var stamped = e with { Sequence = ++_last };
            _events.Add(stamped);
            if (_events.Count > capacity + Math.Max(16, capacity / 10))
            {
                var drop = _events.Count - capacity;
                _events = _events.GetRange(drop, _events.Count - drop);
                _first += drop;
            }

            return stamped;
        }
    }

    public JournalPage Read(long afterSequence, int max)
    {
        lock (_gate)
        {
            var first = _events.Count == 0 ? _last + 1 : _first;
            var from = Math.Max(afterSequence + 1, first);
            var gap = afterSequence + 1 < first && _last >= first;
            var start = (int)(from - first);
            var count = _events.Count == 0 ? 0 : Math.Max(0, Math.Min(max, _events.Count - start));
            IReadOnlyList<AtmEvent> page = count == 0 ? [] : _events.GetRange(start, count);
            return new JournalPage(page, gap, first, _last);
        }
    }

    public void ApplyRetention(DateTimeOffset now)
    {
    }

    public void Flush()
    {
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// Append-only JSON-lines journal in segment files. Each append is written to the OS immediately (survives a process crash) and fsynced on an
/// interval (bounds loss on power failure, a normal ATM fault). On open the last segment is scanned and a torn final line is cut off, so a
/// crash mid-write never poisons the journal; the sequence continues from the last intact event. A sparse index makes paged reads cheap.
/// </summary>
public sealed class FileEventJournal : IEventJournal
{
    private const int IndexEvery = 256;
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _dir;
    private readonly EventProcessingOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger? _logger;
    private readonly object _gate = new();
    private readonly List<Segment> _segments = [];
    private FileStream? _active;
    private long _last;
    private long _lastFsyncTicks;
    private bool _disposed;

    public FileEventJournal(EventProcessingOptions options, TimeProvider? time = null, ILogger? logger = null)
    {
        _options = options;
        _time = time ?? TimeProvider.System;
        _logger = logger;
        _dir = options.JournalDirectory ?? throw new InvalidOperationException("EventProcessingOptions.JournalDirectory must be set to use the file journal.");
        Directory.CreateDirectory(_dir);
        Recover();
        _lastFsyncTicks = Environment.TickCount64;
    }

    public long LastSequence
    {
        get
        {
            lock (_gate)
            {
                return _last;
            }
        }
    }

    public long FirstSequence
    {
        get
        {
            lock (_gate)
            {
                var s = _segments.FirstOrDefault(x => x.Count > 0);
                return s?.FirstSequence ?? _last + 1;
            }
        }
    }

    public int SegmentCount
    {
        get
        {
            lock (_gate)
            {
                return _segments.Count;
            }
        }
    }

    public AtmEvent Append(AtmEvent e)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var stamped = e with { Sequence = _last + 1 };
            var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(EventRecord.From(stamped), Json) + "\n");

            var seg = _segments.Count > 0 ? _segments[^1] : null;
            if (_active is null || seg is null || seg.Bytes >= _options.JournalSegmentBytes)
            {
                RollSegment(stamped.Sequence);
                seg = _segments[^1];
            }

            var offset = seg.Bytes;
            _active!.Write(line);
            _active.Flush();
            seg.AddEvent(stamped.Sequence, stamped.OccurredUtc, offset, line.Length, IndexEvery);
            _last = stamped.Sequence;

            var nowTicks = Environment.TickCount64;
            if (nowTicks - _lastFsyncTicks >= _options.JournalFsyncInterval.TotalMilliseconds)
            {
                _active.Flush(flushToDisk: true);
                _lastFsyncTicks = nowTicks;
            }

            return stamped;
        }
    }

    public JournalPage Read(long afterSequence, int max)
    {
        lock (_gate)
        {
            var first = _segments.FirstOrDefault(s => s.Count > 0)?.FirstSequence ?? _last + 1;
            var from = Math.Max(afterSequence + 1, first);
            var gap = afterSequence + 1 < first && _last >= first;
            var result = new List<AtmEvent>();
            foreach (var seg in _segments)
            {
                if (seg.Count == 0 || seg.LastSequence < from)
                {
                    continue;
                }

                ReadSegment(seg, from, max - result.Count, result);
                if (result.Count >= max)
                {
                    break;
                }
            }

            return new JournalPage(result, gap, first, _last);
        }
    }

    public void ApplyRetention(DateTimeOffset now)
    {
        lock (_gate)
        {
            var cutoff = now - _options.JournalRetention;
            while (_segments.Count > 1 && _segments[0].LastOccurred < cutoff)
            {
                DeleteOldest();
            }

            while (_segments.Count > 1 && _segments.Sum(s => s.Bytes) > _options.JournalMaxTotalBytes)
            {
                DeleteOldest();
            }
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            _active?.Flush(flushToDisk: true);
            _lastFsyncTicks = Environment.TickCount64;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _active?.Flush(flushToDisk: true);
            }
            catch (IOException)
            {
                // closing anyway
            }

            _active?.Dispose();
            _active = null;
        }
    }

    private void DeleteOldest()
    {
        var seg = _segments[0];
        try
        {
            File.Delete(seg.Path);
        }
        catch (IOException ex)
        {
            _logger?.LogWarning(ex, "Could not delete journal segment {Path}.", seg.Path);
            return;
        }

        _segments.RemoveAt(0);
    }

    private void RollSegment(long firstSequence)
    {
        _active?.Flush(flushToDisk: true);
        _active?.Dispose();
        var path = Path.Combine(_dir, $"events-{firstSequence:D20}.jsonl");
        _active = OpenForAppend(path);
        _segments.Add(new Segment(path, firstSequence));
    }

    private void Recover()
    {
        var files = Directory.GetFiles(_dir, "events-*.jsonl").OrderBy(f => f, StringComparer.Ordinal).ToList();
        for (var i = 0; i < files.Count; i++)
        {
            var isLast = i == files.Count - 1;
            var seg = ScanSegment(files[i], repairTail: isLast);
            if (seg is not null)
            {
                _segments.Add(seg);
                if (seg.Count > 0)
                {
                    _last = seg.LastSequence;
                }
            }
        }

        if (_segments.Count > 0)
        {
            var tail = _segments[^1];
            _active = OpenForAppend(tail.Path);
        }
    }

    /// <summary>How long a start waits for a segment still held by the previous agent process, and how often it retries.</summary>
    internal static TimeSpan LockRetryWindow { get; set; } = TimeSpan.FromSeconds(20);

    internal static TimeSpan LockRetryInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Opens a segment during start-up recovery. A service that is started again within seconds of being stopped can find a file
    /// still held by the previous process (observed on the DN200V lab ATM), so a locked file is retried for a bounded time before the
    /// original error is thrown. Missing files and bad paths are not retried.
    /// </summary>
    private FileStream OpenSegment(string path, FileMode mode, FileAccess access, FileShare share)
    {
        var deadline = Environment.TickCount64 + (long)LockRetryWindow.TotalMilliseconds;
        var waited = false;
        while (true)
        {
            try
            {
                var fs = new FileStream(path, mode, access, share, 4096, FileOptions.None);
                if (waited)
                {
                    _logger?.LogInformation("Journal segment {Path} became available after waiting for the previous process to release it.", path);
                }

                return fs;
            }
            catch (IOException ex) when (ex is not (FileNotFoundException or DirectoryNotFoundException or PathTooLongException) && Environment.TickCount64 < deadline)
            {
                if (!waited)
                {
                    _logger?.LogWarning("Journal segment {Path} is in use by another process; waiting up to {Seconds:0} s for it to be released.", path, LockRetryWindow.TotalSeconds);
                    waited = true;
                }

                Thread.Sleep(LockRetryInterval);
            }
        }
    }

    private FileStream OpenForAppend(string path) => OpenSegment(path, FileMode.Append, FileAccess.Write, FileShare.Read);

    private Segment? ScanSegment(string path, bool repairTail)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (!long.TryParse(name.AsSpan("events-".Length), out var firstSeq))
        {
            _logger?.LogWarning("Ignoring unrecognised journal file {Path}.", path);
            return null;
        }

        var seg = new Segment(path, firstSeq);
        long goodEnd = 0;
        using (var fs = OpenSegment(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var buffer = new List<byte>(512);
            long pos = 0;
            int b;
            var br = new BufferedStream(fs, 64 * 1024);
            while ((b = br.ReadByte()) >= 0)
            {
                pos++;
                if (b != '\n')
                {
                    buffer.Add((byte)b);
                    continue;
                }

                var lineStart = pos - buffer.Count - 1;
                var rec = TryParse(buffer.ToArray());
                buffer.Clear();
                if (rec is null)
                {
                    break; // corrupt line: everything from here is untrusted
                }

                seg.AddEvent(rec.Sequence, rec.OccurredUtc, lineStart, (int)(pos - lineStart), IndexEvery);
                goodEnd = pos;
            }
        }

        var length = new FileInfo(path).Length;
        if (goodEnd < length)
        {
            if (repairTail)
            {
                _logger?.LogWarning("Journal segment {Path} had a torn or corrupt tail ({Bytes} bytes). Truncating.", path, length - goodEnd);
                using var fs = OpenSegment(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                fs.SetLength(goodEnd);
            }
            else
            {
                _logger?.LogError("Journal segment {Path} has unreadable data after byte {Offset}. Events after it are not available.", path, goodEnd);
            }
        }

        return seg;
    }

    private static EventRecord? TryParse(byte[] line)
    {
        try
        {
            var rec = JsonSerializer.Deserialize<EventRecord>(line, Json);
            return rec is { Sequence: > 0 } ? rec : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void ReadSegment(Segment seg, long from, int max, List<AtmEvent> into)
    {
        using var fs = new FileStream(seg.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        fs.Seek(seg.OffsetFor(from), SeekOrigin.Begin);
        var buffer = new List<byte>(512);
        var br = new BufferedStream(fs, 64 * 1024);
        var taken = 0;
        int b;
        while (taken < max && (b = br.ReadByte()) >= 0)
        {
            if (b != '\n')
            {
                buffer.Add((byte)b);
                continue;
            }

            var rec = TryParse(buffer.ToArray());
            buffer.Clear();
            if (rec is null)
            {
                continue;
            }

            if (rec.Sequence < from)
            {
                continue;
            }

            if (rec.Sequence > seg.LastSequence)
            {
                break;
            }

            into.Add(rec.ToEvent());
            taken++;
        }
    }

    private sealed class Segment(string path, long firstSequence)
    {
        private readonly List<(long Sequence, long Offset)> _index = [];

        public string Path { get; } = path;

        public long FirstSequence { get; } = firstSequence;

        public long LastSequence { get; private set; } = firstSequence - 1;

        public long Count => LastSequence - FirstSequence + 1;

        public long Bytes { get; private set; }

        public DateTimeOffset LastOccurred { get; private set; } = DateTimeOffset.MinValue;

        public void AddEvent(long sequence, DateTimeOffset occurred, long offset, int length, int indexEvery)
        {
            if (_index.Count == 0 || sequence % indexEvery == 0)
            {
                _index.Add((sequence, offset));
            }

            LastSequence = sequence;
            Bytes = offset + length;
            if (occurred > LastOccurred)
            {
                LastOccurred = occurred;
            }
        }

        public long OffsetFor(long sequence)
        {
            var best = 0L;
            foreach (var (s, o) in _index)
            {
                if (s > sequence)
                {
                    break;
                }

                best = o;
            }

            return best;
        }
    }

    /// <summary>The on-disk shape. Kept separate from <see cref="AtmEvent"/> so the file format changes only on purpose.</summary>
    private sealed class EventRecord
    {
        public long Sequence { get; set; }

        public Guid EventId { get; set; }

        public string AtmId { get; set; } = string.Empty;

        public string? DeviceId { get; set; }

        public DeviceClass? DeviceClass { get; set; }

        public VendorType Vendor { get; set; }

        public EventClass EventClass { get; set; }

        public string EventType { get; set; } = string.Empty;

        public SeverityLevel Severity { get; set; }

        public DateTimeOffset OccurredUtc { get; set; }

        public uint? RawEventId { get; set; }

        public DeviceState? DeviceState { get; set; }

        public DateTime? DeviceTimeLocal { get; set; }

        public Dictionary<string, string>? Attributes { get; set; }

        public string? CorrelationKey { get; set; }

        public Guid? RootEventId { get; set; }

        public static EventRecord From(AtmEvent e) => new()
        {
            Sequence = e.Sequence,
            EventId = e.EventId,
            AtmId = e.AtmId,
            DeviceId = e.DeviceId,
            DeviceClass = e.DeviceClass,
            Vendor = e.Vendor,
            EventClass = e.EventClass,
            EventType = e.EventType,
            Severity = e.Severity,
            OccurredUtc = e.OccurredUtc,
            RawEventId = e.RawEventId,
            DeviceState = e.DeviceState,
            DeviceTimeLocal = e.DeviceTimeLocal,
            Attributes = e.Attributes.Count == 0 ? null : new Dictionary<string, string>(e.Attributes),
            CorrelationKey = e.CorrelationKey,
            RootEventId = e.RootEventId,
        };

        public AtmEvent ToEvent() => new()
        {
            Sequence = Sequence,
            EventId = EventId,
            AtmId = AtmId,
            DeviceId = DeviceId,
            DeviceClass = DeviceClass,
            Vendor = Vendor,
            EventClass = EventClass,
            EventType = EventType,
            Severity = Severity,
            OccurredUtc = OccurredUtc,
            RawEventId = RawEventId,
            DeviceState = DeviceState,
            DeviceTimeLocal = DeviceTimeLocal,
            Attributes = Attributes is null ? EmptyAttributes.Instance : Attributes,
            CorrelationKey = CorrelationKey,
            RootEventId = RootEventId,
        };
    }
}
