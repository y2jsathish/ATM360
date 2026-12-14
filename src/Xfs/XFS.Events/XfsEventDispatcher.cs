using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Atm360.Xfs.Events;

public sealed class XfsEventDispatcherOptions
{
    /// <summary>Capacity for user and execute events. When full the oldest is dropped (repetitive status chatter).</summary>
    public int NormalQueueCapacity { get; set; } = 10_000;

    /// <summary>Capacity for system, service and diagnostic events. These are never dropped silently: overflow is counted and reported.</summary>
    public int CriticalQueueCapacity { get; set; } = 10_000;

    /// <summary>Minimum interval between "events dropped" diagnostics.</summary>
    public TimeSpan DropReportInterval { get; set; } = TimeSpan.FromSeconds(1);
}

/// <summary>
/// Single-consumer, two-priority event bus (Phase 1 section 7.5 rule 4). <see cref="TryEnqueue"/> is called from the
/// message pump thread and never blocks. Delivery to subscribers happens on one dedicated thread, critical events first.
/// </summary>
public sealed class XfsEventDispatcher : IXfsEventSource, IAsyncDisposable
{
    private readonly XfsEventDispatcherOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ConcurrentQueue<XfsEvent> _critical = new();
    private readonly ConcurrentQueue<XfsEvent> _normal = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private ImmutableArray<Subscription> _subscriptions = [];
    private long _sequence;
    private long _received;
    private long _lastEventTicks;
    private long _delivered;
    private long _droppedNormal;
    private long _droppedSinceReport;
    private long _criticalOverflow;
    private long _criticalOverflowUnreported;
    private long _decoderFailures;
    private int _criticalCount;
    private int _normalCount;
    private int _disposed;

    public XfsEventDispatcher(XfsEventDispatcherOptions? options = null, TimeProvider? timeProvider = null, ILogger<XfsEventDispatcher>? logger = null)
    {
        _options = options ?? new XfsEventDispatcherOptions();
        _time = timeProvider ?? TimeProvider.System;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _loop = Task.Factory.StartNew(Loop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
    }

    /// <summary>Called from the pump thread. Never blocks. Returns false only when the event could not be queued.</summary>
    public bool TryEnqueue(XfsEvent xfsEvent)
    {
        ArgumentNullException.ThrowIfNull(xfsEvent);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        Interlocked.Increment(ref _received);
        Interlocked.Exchange(ref _lastEventTicks, _time.GetUtcNow().UtcTicks);
        var stamped = xfsEvent with { Sequence = Interlocked.Increment(ref _sequence) };
        if (IsCritical(stamped))
        {
            if (Interlocked.Increment(ref _criticalCount) > _options.CriticalQueueCapacity)
            {
                Interlocked.Decrement(ref _criticalCount);
                Interlocked.Increment(ref _criticalOverflow);
                Interlocked.Increment(ref _criticalOverflowUnreported);
                _signal.Release();
                return false;
            }

            _critical.Enqueue(stamped);
        }
        else
        {
            if (Interlocked.Increment(ref _normalCount) > _options.NormalQueueCapacity && _normal.TryDequeue(out _))
            {
                Interlocked.Decrement(ref _normalCount);
                Interlocked.Increment(ref _droppedNormal);
                Interlocked.Increment(ref _droppedSinceReport);
            }

            _normal.Enqueue(stamped);
        }

        _signal.Release();
        return true;
    }

    public void RecordDecoderFailure() => Interlocked.Increment(ref _decoderFailures);

    public IDisposable Subscribe(IObserver<XfsEvent> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        return Add(new Subscription(XfsEventFilter.Any, observer.OnNext, observer.OnCompleted));
    }

    public IDisposable Subscribe(XfsEventFilter filter, Action<XfsEvent> handler)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(handler);
        return Add(new Subscription(filter, handler, null));
    }

    public IXfsEventReader OpenReader(XfsEventFilter filter, int capacity = 1024)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        var channel = Channel.CreateBounded<XfsEvent>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleWriter = true,
        });
        var subscription = new Subscription(filter, e => channel.Writer.TryWrite(e), () => channel.Writer.TryComplete());
        var token = Add(subscription);
        return new ChannelEventReader(channel.Reader, token, channel.Writer);
    }

    public XfsEventStatistics GetStatistics() => new(
        Interlocked.Read(ref _received),
        Interlocked.Read(ref _delivered),
        Interlocked.Read(ref _droppedNormal),
        Interlocked.Read(ref _criticalOverflow),
        Interlocked.Read(ref _decoderFailures),
        Volatile.Read(ref _criticalCount) + Volatile.Read(ref _normalCount),
        LastEventOrNull());

    private DateTimeOffset? LastEventOrNull()
    {
        var ticks = Interlocked.Read(ref _lastEventTicks);
        return ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        foreach (var s in ImmutableInterlocked.InterlockedExchange(ref _subscriptions, ImmutableArray<Subscription>.Empty))
        {
            s.Complete?.Invoke();
        }

        _signal.Dispose();
        _stop.Dispose();
    }

    private static bool IsCritical(XfsEvent e) => e is XfsSystemEvent or XfsServiceEvent or XfsDiagnosticEvent;

    private Token Add(Subscription subscription)
    {
        ImmutableInterlocked.Update(ref _subscriptions, static (arr, s) => arr.Add(s), subscription);
        return new Token(this, subscription);
    }

    private void Remove(Subscription subscription)
    {
        ImmutableInterlocked.Update(ref _subscriptions, static (arr, s) => arr.Remove(s), subscription);
    }

    private async Task Loop()
    {
        var lastDropReport = _time.GetTimestamp();
        while (true)
        {
            try
            {
                await _signal.WaitAsync(_options.DropReportInterval, _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            ReportOverflow(ref lastDropReport);
            while (_critical.TryDequeue(out var e) || _normal.TryDequeue(out e))
            {
                if (IsCritical(e))
                {
                    Interlocked.Decrement(ref _criticalCount);
                }
                else
                {
                    Interlocked.Decrement(ref _normalCount);
                }

                Deliver(e);
            }
        }
    }

    private void ReportOverflow(ref long lastDropReport)
    {
        var overflow = Interlocked.Exchange(ref _criticalOverflowUnreported, 0);
        if (overflow > 0)
        {
            Deliver(Diagnostic(XfsDiagnosticKind.CriticalEventOverflow, $"{overflow} critical XFS events could not be queued."));
        }

        if (_time.GetElapsedTime(lastDropReport) < _options.DropReportInterval)
        {
            return;
        }

        var dropped = Interlocked.Exchange(ref _droppedSinceReport, 0);
        lastDropReport = _time.GetTimestamp();
        if (dropped > 0)
        {
            Deliver(Diagnostic(XfsDiagnosticKind.EventsDropped, $"{dropped} low-priority XFS events were dropped (queue full)."));
        }
    }

    private XfsDiagnosticEvent Diagnostic(XfsDiagnosticKind kind, string detail) => new()
    {
        ServiceHandle = 0,
        ServiceClass = XfsServiceClass.Unknown,
        EventClass = XfsEventClass.None,
        EventId = 0,
        ReceivedUtc = _time.GetUtcNow(),
        Sequence = Interlocked.Increment(ref _sequence),
        Kind = kind,
        Detail = detail,
    };

    private void Deliver(XfsEvent e)
    {
        foreach (var s in _subscriptions)
        {
            if (!s.Filter.Matches(e))
            {
                continue;
            }

            try
            {
                s.Handler(e);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An XFS event subscriber threw while handling event {Sequence}; the event was skipped for that subscriber.", e.Sequence);
            }
        }

        Interlocked.Increment(ref _delivered);
    }

    private sealed record Subscription(XfsEventFilter Filter, Action<XfsEvent> Handler, Action? Complete);

    private sealed class Token(XfsEventDispatcher owner, Subscription subscription) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Remove(subscription);
            }
        }
    }

    private sealed class ChannelEventReader(ChannelReader<XfsEvent> reader, IDisposable token, ChannelWriter<XfsEvent> writer) : IXfsEventReader
    {
        public ChannelReader<XfsEvent> Reader { get; } = reader;

        public void Dispose()
        {
            token.Dispose();
            writer.TryComplete();
        }
    }
}
