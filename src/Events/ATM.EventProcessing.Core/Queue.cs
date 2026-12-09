using Atm360.Monitoring;

namespace Atm360.EventProcessing;

/// <summary>
/// Bounded two-priority queue between the device threads and the processor. Events at or above <see cref="EventProcessingOptions.CriticalQueueFrom"/>
/// are served first and have their own capacity, so a flood of routine events can never push out a fault. Both queues drop the oldest entry when
/// full (memory must stay bounded), but the two drop counts are kept apart and surfaced as an EventsDropped event, so a loss is never silent.
/// </summary>
public sealed class EventQueue : IEventSubmitter, IDisposable
{
    private readonly EventProcessingOptions _options;
    private readonly object _gate = new();
    private readonly Queue<AtmEvent> _normal = new();
    private readonly Queue<AtmEvent> _critical = new();
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private long _droppedNormal;
    private long _droppedCritical;
    private long _reportedNormal;
    private long _reportedCritical;
    private bool _disposed;

    public EventQueue(EventProcessingOptions options) => _options = options;

    public int Depth
    {
        get
        {
            lock (_gate)
            {
                return _normal.Count + _critical.Count;
            }
        }
    }

    public bool Submit(AtmEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var dropped = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            if (e.Severity >= _options.CriticalQueueFrom)
            {
                if (_critical.Count >= _options.CriticalQueueCapacity)
                {
                    _critical.Dequeue();
                    _droppedCritical++;
                    dropped = true;
                }

                _critical.Enqueue(e);
            }
            else
            {
                if (_normal.Count >= _options.NormalQueueCapacity)
                {
                    _normal.Dequeue();
                    _droppedNormal++;
                    dropped = true;
                }

                _normal.Enqueue(e);
            }
        }

        if (!dropped)
        {
            // one permit per item present; a drop replaces an item, so no new permit
            _signal.Release();
        }

        return true;
    }

    public bool TryDequeue(out AtmEvent e)
    {
        lock (_gate)
        {
            if (_critical.Count > 0)
            {
                e = _critical.Dequeue();
                return true;
            }

            if (_normal.Count > 0)
            {
                e = _normal.Dequeue();
                return true;
            }
        }

        e = null!;
        return false;
    }

    /// <summary>Waits until an event may be available or the timeout passes. A true result does not guarantee an item (a drop can leave a spare permit).</summary>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);

    /// <summary>Drops since the last call, for the processor to report as one EventsDropped event.</summary>
    public (long Normal, long Critical) TakeDropped()
    {
        lock (_gate)
        {
            var n = _droppedNormal - _reportedNormal;
            var c = _droppedCritical - _reportedCritical;
            _reportedNormal = _droppedNormal;
            _reportedCritical = _droppedCritical;
            return (n, c);
        }
    }

    public (long Normal, long Critical) TotalDropped
    {
        get
        {
            lock (_gate)
            {
                return (_droppedNormal, _droppedCritical);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
    }
}
