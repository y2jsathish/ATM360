using Atm360.Api.Contracts;

namespace Atm360.Web.Services.Live;

/// <summary>
/// Protects the UI from duplicate, out-of-order and implausibly-timed pushes. It makes no status decisions: the API's projection engine is the only place
/// ATM state is derived. The guard only decides whether a pushed message is worth showing.
/// </summary>
public sealed class LiveGuard(TimeProvider time, int capacity = 5000, int maxFutureMinutes = 5)
{
    private readonly object _gate = new();
    private readonly HashSet<Guid> _seenEvents = [];
    private readonly Queue<Guid> _order = new();
    private readonly Dictionary<string, DateTimeOffset> _status = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, (DateTimeOffset LastSeen, string ETag)> _alerts = [];
    private readonly Dictionary<string, DateTimeOffset> _heartbeat = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _health = new(StringComparer.OrdinalIgnoreCase);

    public int Rejected { get; private set; }

    private bool Plausible(DateTimeOffset t) => t <= time.GetUtcNow().AddMinutes(maxFutureMinutes) && t.Year >= 2000;

    public bool AcceptEvent(EventDto e)
    {
        lock (_gate)
        {
            if (!Plausible(e.OccurredUtc) || !_seenEvents.Add(e.EventId))
            {
                Rejected++;
                return false;
            }

            _order.Enqueue(e.EventId);
            while (_order.Count > capacity)
            {
                _seenEvents.Remove(_order.Dequeue());
            }

            return true;
        }
    }

    public bool AcceptStatus(AtmStatusChangedDto c)
    {
        lock (_gate)
        {
            if (!Plausible(c.AtUtc) || (_status.TryGetValue(c.TerminalId, out var last) && c.AtUtc <= last))
            {
                Rejected++;
                return false;
            }

            _status[c.TerminalId] = c.AtUtc;
            return true;
        }
    }

    /// <summary>A heartbeat is shown only if it is newer than the last one shown for that terminal and its time is plausible.</summary>
    public bool AcceptHeartbeat(HeartbeatSeenDto h) => AcceptNewer(_heartbeat, h.TerminalId, h.SeenUtc);

    /// <summary>The scorer's calculation time orders health pushes; an older or repeated calculation is dropped.</summary>
    public bool AcceptHealth(HealthChangedDto h) => AcceptNewer(_health, h.TerminalId, h.CalculatedUtc);

    private bool AcceptNewer(Dictionary<string, DateTimeOffset> map, string terminalId, DateTimeOffset at)
    {
        lock (_gate)
        {
            if (!Plausible(at) || (map.TryGetValue(terminalId, out var last) && at <= last))
            {
                Rejected++;
                return false;
            }

            map[terminalId] = at;
            return true;
        }
    }

    public bool AcceptAlert(AlertDto a)
    {
        lock (_gate)
        {
            if (!Plausible(a.LastSeenUtc))
            {
                Rejected++;
                return false;
            }

            if (_alerts.TryGetValue(a.AlertId, out var prev) && (prev.ETag == a.ETag || a.LastSeenUtc < prev.LastSeen))
            {
                Rejected++;
                return false;
            }

            _alerts[a.AlertId] = (a.LastSeenUtc, a.ETag);
            return true;
        }
    }

    /// <summary>After a reconnect the authoritative state is reloaded from REST; remembered ordering for status and alerts is dropped so the reload is not rejected as stale.</summary>
    public void ResetOrdering()
    {
        lock (_gate)
        {
            _status.Clear();
            _alerts.Clear();
            _heartbeat.Clear();
            _health.Clear();
        }
    }
}

/// <summary>Reconnect delays: 0, 2, 4, 8 ... capped, with jitter. It never gives up, because a monitoring screen should recover on its own.</summary>
public sealed class ExponentialBackoffPolicy(TimeSpan? cap = null, Random? random = null) : Microsoft.AspNetCore.SignalR.Client.IRetryPolicy
{
    private readonly TimeSpan _cap = cap ?? TimeSpan.FromSeconds(60);
    private readonly Random _random = random ?? Random.Shared;

    public static TimeSpan DelayFor(long previousRetryCount, TimeSpan cap, double jitter01)
    {
        if (previousRetryCount == 0)
        {
            return TimeSpan.Zero;
        }

        var seconds = Math.Min(Math.Pow(2, Math.Min(previousRetryCount, 20)), cap.TotalSeconds);
        return TimeSpan.FromSeconds(seconds * (0.8 + (0.4 * jitter01)));
    }

    public TimeSpan? NextRetryDelay(Microsoft.AspNetCore.SignalR.Client.RetryContext retryContext) =>
        DelayFor(retryContext.PreviousRetryCount, _cap, _random.NextDouble());
}
