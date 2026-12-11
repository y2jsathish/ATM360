using Atm360.Xfs;
using Atm360.Xfs.Events;
using Atm360.XfsExplorer.Core;

namespace Atm360.XfsExplorer.Diagnostics;

/// <summary>
/// Registers for XFS events (WFSRegister, read-only) and keeps a bounded, searchable history. Pause holds incoming events aside and
/// releases them on resume, so nothing is lost while an engineer reads the screen.
/// </summary>
public sealed class EventMonitor : IDisposable
{
    public const int DefaultCapacity = 10_000;

    private readonly IXfsEventSource _source;
    private readonly Func<ushort, (string Name, DeviceClassId Class)> _resolve;
    private readonly TimeProvider _time;
    private readonly int _capacity;
    private readonly Lock _gate = new();
    private readonly List<ExplorerEvent> _events = [];
    private readonly List<ExplorerEvent> _held = [];
    private IDisposable? _subscription;
    private bool _paused;
    private long _total;
    private long _evicted;

    public EventMonitor(IXfsEventSource source, Func<ushort, (string Name, DeviceClassId Class)> resolve, TimeProvider? time = null, int capacity = DefaultCapacity)
    {
        _source = source;
        _resolve = resolve;
        _time = time ?? TimeProvider.System;
        _capacity = Math.Max(1, capacity);
    }

    public event Action<ExplorerEvent>? EventReceived;

    public bool Paused
    {
        get
        {
            lock (_gate)
            {
                return _paused;
            }
        }
    }

    public long TotalReceived => Interlocked.Read(ref _total);

    public long Evicted => Interlocked.Read(ref _evicted);

    public int HeldWhilePaused
    {
        get
        {
            lock (_gate)
            {
                return _held.Count;
            }
        }
    }

    public void Start()
    {
        _subscription ??= _source.Subscribe(XfsEventFilter.Any, OnEvent);
    }

    /// <summary>WFSRegister on a session for the given classes (default: all four).</summary>
    public static ValueTask RegisterAsync(IXfsSession session, XfsEventClass classes = XfsEventClass.All, CancellationToken ct = default) =>
        session.RegisterAsync(classes, ct);

    private long _synthetic;

    /// <summary>
    /// Adds an event the Explorer produced itself (for example a status change seen by polling) to the same list, pause handling and
    /// notifications as events from the XFS manager. Its sequence number starts at 1,000,000,000 so it never collides with a real one.
    /// </summary>
    public void Publish(Func<long, ExplorerEvent> build)
    {
        ArgumentNullException.ThrowIfNull(build);
        var e = build(1_000_000_000L + Interlocked.Increment(ref _synthetic));
        _ = Interlocked.Increment(ref _total);
        lock (_gate)
        {
            if (_paused)
            {
                _held.Add(e);
                return;
            }

            Append(e);
        }

        EventReceived?.Invoke(e);
    }

    public void Pause()
    {
        lock (_gate)
        {
            _paused = true;
        }
    }

    public void Resume()
    {
        List<ExplorerEvent> released;
        lock (_gate)
        {
            _paused = false;
            released = [.. _held];
            _held.Clear();
            foreach (var e in released)
            {
                Append(e);
            }
        }

        foreach (var e in released)
        {
            EventReceived?.Invoke(e);
        }
    }

    public IReadOnlyList<ExplorerEvent> Snapshot(EventFilter? filter = null)
    {
        lock (_gate)
        {
            return filter is null ? [.. _events] : [.. _events.Where(filter.Matches)];
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _events.Clear();
            _held.Clear();
        }
    }

    public void Dispose()
    {
        _subscription?.Dispose();
        _subscription = null;
    }

    private void OnEvent(XfsEvent e)
    {
        var (name, cls) = _resolve(e.ServiceHandle);
        var mapped = Map(e, name, cls);
        _ = Interlocked.Increment(ref _total);
        lock (_gate)
        {
            if (_paused)
            {
                _held.Add(mapped);
                return;
            }

            Append(mapped);
        }

        EventReceived?.Invoke(mapped);
    }

    private void Append(ExplorerEvent e)
    {
        _events.Add(e);
        if (_events.Count > _capacity)
        {
            _events.RemoveAt(0);
            _ = Interlocked.Increment(ref _evicted);
        }
    }

    internal ExplorerEvent Map(XfsEvent e, string service, DeviceClassId cls)
    {
        var (eventClass, name, severity) = Classify(e);
        var data = e.Payload switch
        {
            null => "(no decoded payload)",
            string s => s,
            var o => System.Text.Json.JsonSerializer.Serialize(o, o.GetType()),
        };
        if (e is XfsDiagnosticEvent d && d.Detail is not null)
        {
            data = d.Detail;
        }

        return new ExplorerEvent(e.Sequence, e.ReceivedUtc == default ? _time.GetUtcNow() : e.ReceivedUtc, service, cls, eventClass, e.EventId, name, data, severity, e.ResultCode);
    }

    private static (ExplorerEventClass, string, Severity) Classify(XfsEvent e) => e switch
    {
        XfsDiagnosticEvent d => (ExplorerEventClass.Diagnostic, d.Kind.ToString(), d.Kind is XfsDiagnosticKind.ServiceHung or XfsDiagnosticKind.MessagePumpFaulted or XfsDiagnosticKind.CriticalEventOverflow ? Severity.Error : Severity.Warning),
        XfsSystemEvent => (ExplorerEventClass.System, SystemName(e.EventId), e.EventId switch
        {
            XfsSystemEventIds.HardwareError or XfsSystemEventIds.FraudAttempt or XfsSystemEventIds.SoftwareError or XfsSystemEventIds.VersionError => Severity.Error,
            XfsSystemEventIds.UserError or XfsSystemEventIds.DeviceStatus or XfsSystemEventIds.UndeliverableMessage or XfsSystemEventIds.LockRequested => Severity.Warning,
            _ => Severity.Info,
        }),
        XfsExecuteEvent => (ExplorerEventClass.Execute, ServiceEventName("EXECUTE_EVENT", e), Severity.Info),
        XfsUserEvent => (ExplorerEventClass.User, ServiceEventName("USER_EVENT", e), Severity.Warning),
        _ => (ExplorerEventClass.Service, ServiceEventName("SERVICE_EVENT", e), Severity.Info),
    };

    /// <summary>
    /// XFS numbers class events from the class base (service class x 100). The name carries that offset (for example
    /// <c>IDC_SERVICE_EVENT_201 (+1)</c>) so it can be looked up in the class specification; no meaning is guessed here.
    /// </summary>
    public static string ServiceEventName(string kind, XfsEvent e)
    {
        if (e.ServiceClass == XfsServiceClass.Unknown)
        {
            return $"{kind}_{e.EventId}";
        }

        var offset = (long)e.EventId - ((long)e.ServiceClass * 100);
        var name = offset is > 0 and < 100
            ? $"{e.ServiceClass.ToString().ToUpperInvariant()}_{kind}_{e.EventId} (+{offset})"
            : $"{e.ServiceClass.ToString().ToUpperInvariant()}_{kind}_{e.EventId}";
        return Observed.TryGetValue((e.ServiceClass, e.EventId), out var note) ? $"{name} - {note}" : name;
    }

    /// <summary>What an event meant when it was seen together with a known physical action on the DN200V. Observation, not specification.</summary>
    private static readonly Dictionary<(XfsServiceClass, uint), string> Observed = new()
    {
        [(XfsServiceClass.Cdm, 301)] = "seen when the safe door was opened",
        [(XfsServiceClass.Cdm, 302)] = "seen when the safe door was closed",
        [(XfsServiceClass.Cim, 1301)] = "seen when the safe door was opened",
        [(XfsServiceClass.Cim, 1302)] = "seen when the safe door was closed",
    };

    public static string SystemName(uint id) => id switch
    {
        XfsSystemEventIds.UndeliverableMessage => "WFS_SYSE_UNDELIVERABLE_MSG",
        XfsSystemEventIds.HardwareError => "WFS_SYSE_HARDWARE_ERROR",
        XfsSystemEventIds.VersionError => "WFS_SYSE_VERSION_ERROR",
        XfsSystemEventIds.DeviceStatus => "WFS_SYSE_DEVICE_STATUS",
        XfsSystemEventIds.ApplicationDisconnect => "WFS_SYSE_APP_DISCONNECT",
        XfsSystemEventIds.SoftwareError => "WFS_SYSE_SOFTWARE_ERROR",
        XfsSystemEventIds.UserError => "WFS_SYSE_USER_ERROR",
        XfsSystemEventIds.LockRequested => "WFS_SYSE_LOCK_REQUESTED",
        XfsSystemEventIds.FraudAttempt => "WFS_SYSE_FRAUD_ATTEMPT",
        _ => $"SYSTEM_EVENT_{id}",
    };
}
