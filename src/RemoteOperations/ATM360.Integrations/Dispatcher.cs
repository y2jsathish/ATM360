using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Atm360.Integrations;

public interface IIntegrationPublisher
{
    /// <summary>Queues an event for every connector that wants it. Never blocks and never throws: an integration problem must not affect alerting or operations.</summary>
    void Publish(IntegrationEvent e);
}

public sealed class NullIntegrationPublisher : IIntegrationPublisher
{
    public void Publish(IntegrationEvent e)
    {
    }
}

public sealed record DeadLetter(string Connector, Guid EventId, IntegrationKind Kind, string TerminalId, DateTimeOffset AtUtc, string Error, int Attempts);

public sealed record ConnectorStatus(string Name, string Type, long Sent, long Failed, long DeadLettered, long Dropped, int Queued, string? LastError, DateTimeOffset? LastSuccessUtc);

/// <summary>
/// One queue and one worker per connector, so a slow Splunk does not hold up Teams, and events for one connector stay in order (a ticket is created before it is resolved).
/// A temporary failure is retried with exponential back-off and jitter; a permanent failure, or the last attempt, moves the event to a bounded dead-letter list. A full queue drops
/// the oldest event and counts it. The queues are in memory: events not yet delivered are lost if the process stops. That is a known gap, not a feature.
/// </summary>
public sealed class IntegrationDispatcher : BackgroundService, IIntegrationPublisher
{
    private const int DeadLetterCapacity = 200;
    private readonly IntegrationOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<IntegrationDispatcher> _log;
    private readonly List<Lane> _lanes;
    private readonly ConcurrentQueue<DeadLetter> _dead = new();
    private readonly ConcurrentDictionary<Guid, byte> _seen = new();
    private readonly ConcurrentQueue<Guid> _seenOrder = new();
    private readonly Func<double> _random;

    private sealed class Lane(IConnector connector, ConnectorOptions options, int capacity)
    {
        public IConnector Connector { get; } = connector;

        public ConnectorOptions Options { get; } = options;

        public Channel<IntegrationEvent> Queue { get; } = Channel.CreateBounded<IntegrationEvent>(new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

        public long Sent;
        public long Failed;
        public long Dead;
        public long Dropped;
        public string? LastError;
        public DateTimeOffset? LastSuccess;
    }

    public IntegrationDispatcher(IntegrationOptions options, IEnumerable<(IConnector Connector, ConnectorOptions Options)> connectors, TimeProvider time, ILogger<IntegrationDispatcher> log, Func<double>? random = null)
    {
        _options = options;
        _time = time;
        _log = log;
        _random = random ?? Random.Shared.NextDouble;
        _lanes = [.. connectors.Select(c => new Lane(c.Connector, c.Options, options.QueueCapacity))];
    }

    public IReadOnlyList<DeadLetter> DeadLetters => [.. _dead];

    public IReadOnlyList<ConnectorStatus> Status() =>
        [.. _lanes.Select(l => new ConnectorStatus(l.Connector.Name, l.Connector.Type, Interlocked.Read(ref l.Sent), Interlocked.Read(ref l.Failed), Interlocked.Read(ref l.Dead), Interlocked.Read(ref l.Dropped), l.Queue.Reader.Count, l.LastError, l.LastSuccess))];

    public void Publish(IntegrationEvent e)
    {
        try
        {
            if (!_seen.TryAdd(e.Id, 0))
            {
                return;   // the same event id twice is one delivery
            }

            _seenOrder.Enqueue(e.Id);
            while (_seenOrder.Count > 5000 && _seenOrder.TryDequeue(out var old))
            {
                _seen.TryRemove(old, out _);
            }

            foreach (var lane in _lanes.Where(l => l.Options.Wants(e)))
            {
                if (lane.Queue.Reader.Count >= _options.QueueCapacity)
                {
                    Interlocked.Increment(ref lane.Dropped);
                }

                lane.Queue.Writer.TryWrite(e);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "An integration event could not be queued.");
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(_lanes.Select(l => Task.Run(() => RunLaneAsync(l, stoppingToken), stoppingToken)));

    private async Task RunLaneAsync(Lane lane, CancellationToken ct)
    {
        try
        {
            await foreach (var e in lane.Queue.Reader.ReadAllAsync(ct))
            {
                await DeliverAsync(lane, e, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }

    /// <summary>Runs every lane until its queue is empty. For tests, which have no background service host.</summary>
    internal async Task DrainAsync(CancellationToken ct)
    {
        foreach (var lane in _lanes)
        {
            while (lane.Queue.Reader.TryRead(out var e))
            {
                await DeliverAsync(lane, e, ct);
            }
        }
    }

    private async Task DeliverAsync(Lane lane, IntegrationEvent e, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            SendOutcome r;
            try
            {
                r = await lane.Connector.SendAsync(e, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                r = SendOutcome.Retry(ex.GetType().Name);   // a connector bug is treated as temporary, never allowed to kill the lane
            }

            if (r.Ok)
            {
                Interlocked.Increment(ref lane.Sent);
                lane.LastSuccess = _time.GetUtcNow();
                lane.LastError = null;
                return;
            }

            Interlocked.Increment(ref lane.Failed);
            lane.LastError = r.Error;
            if (r.Permanent || attempt >= _options.MaxAttempts)
            {
                Interlocked.Increment(ref lane.Dead);
                _dead.Enqueue(new DeadLetter(lane.Connector.Name, e.Id, e.Kind, e.TerminalId, _time.GetUtcNow(), r.Error ?? "failed", attempt));
                while (_dead.Count > DeadLetterCapacity && _dead.TryDequeue(out _))
                {
                }

                _log.LogWarning("Integration {Connector} gave up on {Kind} for {Terminal}: {Error}", lane.Connector.Name, e.Kind, e.TerminalId, r.Error);
                return;
            }

            var delay = TimeSpan.FromTicks((long)Math.Min(_options.MaxDelay.Ticks, _options.BaseDelay.Ticks * Math.Pow(2, attempt - 1)));
            delay += TimeSpan.FromTicks((long)(delay.Ticks * 0.2 * _random()));
            await Task.Delay(delay, _time, ct);
        }
    }
}
