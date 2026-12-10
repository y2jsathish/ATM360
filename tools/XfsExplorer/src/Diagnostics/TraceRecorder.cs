using System.Text.Json;
using Atm360.XfsExplorer.Core;

namespace Atm360.XfsExplorer.Diagnostics;

/// <summary>
/// Records everything that happens in a session for vendor certification: connections, status calls, event notifications, raw structures,
/// errors and safety denials. Bounded (oldest entries are discarded first; the count discarded is kept) so a long soak cannot exhaust memory.
/// </summary>
public sealed class TraceRecorder(TimeProvider? time = null, int capacity = TraceRecorder.DefaultCapacity)
{
    public const int DefaultCapacity = 50_000;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly List<TraceEntry> _entries = [];
    private long _sequence;
    private long _discarded;

    public event Action<TraceEntry>? EntryRecorded;

    public long Discarded => Interlocked.Read(ref _discarded);

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public TraceEntry Record(TraceKind kind, string? service, string summary, string? detail = null)
    {
        lock (_gate)
        {
            var entry = new TraceEntry(++_sequence, _time.GetUtcNow(), kind, service, summary, detail);
            _entries.Add(entry);
            if (_entries.Count > Math.Max(1, capacity))
            {
                _entries.RemoveAt(0);
                _discarded++;
            }

            EntryRecorded?.Invoke(entry);
            return entry;
        }
    }

    public IReadOnlyList<TraceEntry> Snapshot(TraceKind? kind = null)
    {
        lock (_gate)
        {
            return kind is null ? [.. _entries] : [.. _entries.Where(e => e.Kind == kind)];
        }
    }

    public void RecordConnection(ConnectionInfo c) =>
        Record(c.State == ConnectionState.Error ? TraceKind.Error : TraceKind.Connection, c.LogicalName,
            $"{c.LogicalName} {c.State}" + (c.LastResultCode is { } rc && rc != 0 ? $" (result {rc})" : string.Empty),
            c.LastError ?? $"handle={c.ServiceHandle} service={c.ServiceVersion} spi={c.SpiVersion} openMs={c.OpenElapsedMs}");

    public void RecordStatus(StatusCapture s)
    {
        Record(s.Success ? TraceKind.Status : TraceKind.Error, s.LogicalName,
            $"WFSGetInfo cat={s.Category} {(s.Success ? "ok" : "failed")} in {s.ElapsedMs} ms, health {s.Health}", s.ParsedJson ?? s.ErrorText);
        if (s.Raw is not null)
        {
            Record(TraceKind.RawStructure, s.LogicalName,
                $"WFSRESULT req={s.Raw.RequestId} hService={s.Raw.ServiceHandle} result={s.Raw.ResultCode} buffer=0x{s.Raw.BufferAddress:X} bytes={s.Raw.BufferBytesCaptured}",
                s.Raw.BufferHex.Length > 0 ? s.Raw.BufferHex : s.Raw.BufferNote);
        }
    }

    public void RecordEvent(ExplorerEvent e) =>
        Record(TraceKind.Event, e.Service, $"{e.EventClass} {e.EventName} ({e.EventCode}) [{e.Severity}]", e.Data);

    public void RecordSafetyDenial(SafetyAuditEntry e) =>
        Record(TraceKind.Safety, null, $"BLOCKED {e.Operation}", e.Detail);

    public void Attach(ConnectivityService connectivity) => connectivity.StateChanged += (_, c) =>
    {
        if (c.State != ConnectionState.Busy)
        {
            RecordConnection(c);
        }
    };

    public void Attach(EventMonitor monitor) => monitor.EventReceived += RecordEvent;

    /// <summary>Applies the retention policy: drops entries older than <paramref name="maxAge"/>. Returns how many were removed.</summary>
    public int ApplyRetention(TimeSpan maxAge)
    {
        lock (_gate)
        {
            var cut = _time.GetUtcNow() - maxAge;
            var removed = _entries.RemoveAll(e => e.Timestamp < cut);
            _discarded += removed;
            return removed;
        }
    }

    public string ToJson() => JsonSerializer.Serialize(Snapshot(), new JsonSerializerOptions { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
}
