using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Atm360.EventProcessing;

/// <summary>Real-time fan-out of journaled events. Everything published here already has its final sequence.</summary>
public interface IEventBus : IObservable<AtmEvent>
{
    /// <summary>Calls <paramref name="handler"/> on the publisher's thread for each matching event. Keep it short, or use a reader. A throwing handler is isolated.</summary>
    IDisposable Subscribe(EventSubscriptionFilter filter, Action<AtmEvent> handler);

    /// <summary>A bounded pull-based reader for live events. When the consumer lags, the oldest buffered events are dropped and counted.</summary>
    EventReader OpenReader(EventSubscriptionFilter? filter = null, int capacity = 1024);

    /// <summary>
    /// A reader that first serves every journaled event after <paramref name="afterSequence"/> and then continues live with no gap and no
    /// duplicate. This is how a late-starting or reconnecting consumer (a dashboard, a SignalR client, the SQL writer) catches up.
    /// </summary>
    EventReader OpenReaderWithReplay(EventSubscriptionFilter? filter, long afterSequence, int capacity = 1024);

    long LastPublishedSequence { get; }
}

/// <summary>
/// Pull-based consumer endpoint. Phase one (optional) serves journal pages lazily, so the consumer's own pace is the back-pressure; phase two
/// serves the live buffer. Live events that arrive during phase one are held (bounded) and not lost. One consumer per reader.
/// </summary>
public sealed class EventReader : IDisposable
{
    private readonly EventSubscriptionFilter _filter;
    private readonly int _capacity;
    private readonly Action<EventReader> _onDispose;
    private readonly IEventJournal? _journal;
    private readonly int _pageSize;
    private readonly object _gate = new();
    private readonly Queue<AtmEvent> _live = new();
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private long _replayCursor;
    private readonly long _cutoff;
    private bool _replaying;
    private Queue<AtmEvent> _page = new();
    private long _dropped;
    private bool _disposed;

    internal EventReader(EventSubscriptionFilter filter, int capacity, Action<EventReader> onDispose, IEventJournal? journal = null, long afterSequence = 0, long cutoff = 0, int pageSize = 500)
    {
        _filter = filter;
        _capacity = Math.Max(1, capacity);
        _onDispose = onDispose;
        _journal = journal;
        _pageSize = pageSize;
        _cutoff = cutoff;
        _replayCursor = afterSequence;
        _replaying = journal is not null && afterSequence < cutoff;
    }

    /// <summary>Live events dropped because the consumer fell behind.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>True when the requested start was older than the journal retains: the consumer missed events it cannot get back.</summary>
    public bool ReplayGap { get; private set; }

    public long FirstSequenceServed { get; private set; }

    internal void Deliver(AtmEvent e)
    {
        if (!_filter.Matches(e))
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_live.Count >= _capacity)
            {
                _live.Dequeue();
                Interlocked.Increment(ref _dropped);
                _live.Enqueue(e);
                return; // one item replaced another, so the permit count is unchanged
            }

            _live.Enqueue(e);
        }

        _signal.Release();
    }

    /// <summary>The next event, or null once the reader is disposed.</summary>
    public async ValueTask<AtmEvent?> ReadAsync(CancellationToken ct = default)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (TryServeReplay(out var replayed))
            {
                return replayed;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    return null;
                }

                while (_live.Count > 0)
                {
                    var e = _live.Dequeue();
                    if (e.Sequence > _cutoff)
                    {
                        return e;
                    }
                }
            }

            try
            {
                await _signal.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        }
    }

    public async IAsyncEnumerable<AtmEvent> ReadAllAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        while (await ReadAsync(ct).ConfigureAwait(false) is { } e)
        {
            yield return e;
        }
    }

    public bool TryRead(out AtmEvent e)
    {
        if (TryServeReplay(out var replayed) && replayed is not null)
        {
            e = replayed;
            return true;
        }

        lock (_gate)
        {
            while (_live.Count > 0)
            {
                var x = _live.Dequeue();
                if (x.Sequence > _cutoff)
                {
                    e = x;
                    return true;
                }
            }
        }

        e = null!;
        return false;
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
        }

        _onDispose(this);
        _signal.Release();
    }

    private bool TryServeReplay(out AtmEvent? e)
    {
        e = null;
        if (_page.Count > 0)
        {
            e = _page.Dequeue();
            return true;
        }

        if (!_replaying)
        {
            return false;
        }

        while (true)
        {
            if (_page.Count > 0)
            {
                e = _page.Dequeue();
                return true;
            }

            var page = _journal!.Read(_replayCursor, _pageSize);
            ReplayGap |= page.HasGap;

            if (page.Events.Count == 0)
            {
                _replaying = false;
                return false;
            }

            var next = new Queue<AtmEvent>();
            foreach (var ev in page.Events)
            {
                _replayCursor = ev.Sequence;
                if (ev.Sequence > _cutoff)
                {
                    _replaying = false;
                    break;
                }

                if (FirstSequenceServed == 0)
                {
                    FirstSequenceServed = ev.Sequence;
                }

                if (_filter.Matches(ev))
                {
                    next.Enqueue(ev with { IsReplay = true });
                }
            }

            _page = next;
            if (_replayCursor >= _cutoff)
            {
                _replaying = false;
            }

            if (_page.Count == 0 && !_replaying)
            {
                return false;
            }
        }
    }
}

public sealed class EventBus(EventProcessingMetrics metrics, EventProcessingOptions options, IEventJournal? journal = null, ILogger<EventBus>? logger = null) : IEventBus
{
    private readonly object _gate = new();
    private ImmutableArray<Sub> _subs = [];
    private ImmutableArray<EventReader> _readers = [];
    private long _lastPublished;

    public long LastPublishedSequence
    {
        get
        {
            lock (_gate)
            {
                return _lastPublished;
            }
        }
    }

    public void Publish(AtmEvent e)
    {
        ImmutableArray<Sub> subs;
        lock (_gate)
        {
            _lastPublished = e.Sequence;
            subs = _subs;
            // readers take the event under the same lock that registration uses to capture its cutoff, which is what makes catch-up gap free
            foreach (var r in _readers)
            {
                r.Deliver(e);
            }
        }

        foreach (var s in subs)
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
                metrics.SubscriberFailed();
                logger?.LogWarning(ex, "An event subscriber threw while handling event {EventId}.", e.EventId);
            }
        }

        metrics.Published();
    }

    public IDisposable Subscribe(IObserver<AtmEvent> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        return Subscribe(EventSubscriptionFilter.Any, observer.OnNext);
    }

    public IDisposable Subscribe(EventSubscriptionFilter filter, Action<AtmEvent> handler)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(handler);
        var sub = new Sub(filter, handler);
        lock (_gate)
        {
            _subs = _subs.Add(sub);
        }

        return new Unsub(this, sub);
    }

    public EventReader OpenReader(EventSubscriptionFilter? filter = null, int capacity = 1024)
    {
        var reader = new EventReader(filter ?? EventSubscriptionFilter.Any, capacity, Remove);
        lock (_gate)
        {
            _readers = _readers.Add(reader);
        }

        return reader;
    }

    public EventReader OpenReaderWithReplay(EventSubscriptionFilter? filter, long afterSequence, int capacity = 1024)
    {
        if (journal is null)
        {
            throw new InvalidOperationException("Replay needs an event journal.");
        }

        lock (_gate)
        {
            var reader = new EventReader(
                filter ?? EventSubscriptionFilter.Any,
                Math.Max(capacity, options.CatchUpLiveBuffer),
                Remove,
                journal,
                Math.Max(0, afterSequence),
                journal.LastSequence,
                options.ReplayPageSize);
            _readers = _readers.Add(reader);
            return reader;
        }
    }

    private void Remove(EventReader r)
    {
        lock (_gate)
        {
            _readers = _readers.Remove(r);
        }
    }

    private sealed record Sub(EventSubscriptionFilter Filter, Action<AtmEvent> Handler);

    private sealed class Unsub(EventBus bus, Sub sub) : IDisposable
    {
        public void Dispose()
        {
            lock (bus._gate)
            {
                bus._subs = bus._subs.Remove(sub);
            }
        }
    }
}
