using Atm360.Monitoring;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Atm360.EventProcessing;

/// <summary>
/// The synchronous heart of the engine: dedup, filter, correlate, journal, publish. It has no threads and no timers, and it takes its clock from
/// the events, so it can be tested and replayed deterministically. <see cref="EventProcessor"/> is the one thread that drives it.
/// </summary>
public sealed class EventPipeline(
    WindowDeduplicator dedup,
    EventFilter filter,
    CorrelationEngine correlation,
    IEventJournal journal,
    EventBus bus,
    EventProcessingMetrics metrics,
    ILogger<EventPipeline>? logger = null)
{
    private readonly List<AtmEvent> _scratch = [];

    public void Process(AtmEvent e)
    {
        _scratch.Clear();
        if (!EventTypes.IsMeta(e.EventType) && e.EventClass != EventClass.Agent)
        {
            var summaries = new List<AtmEvent>();
            var forward = dedup.Admit(e, summaries);
            foreach (var s in summaries)
            {
                metrics.SummaryEmitted();
                Admit(s);
            }

            if (!forward)
            {
                metrics.Deduplicated();
                return;
            }
        }

        Admit(e);
    }

    /// <summary>Housekeeping at the idle tick: close finished dedup bursts and expire correlation state.</summary>
    public void Tick(DateTimeOffset now)
    {
        var summaries = new List<AtmEvent>();
        dedup.Tick(now, summaries);
        foreach (var s in summaries)
        {
            metrics.SummaryEmitted();
            Admit(s);
        }

        correlation.Expire(now);
    }

    /// <summary>Reports events the queue had to drop, as one event, so the loss is visible in the stream.</summary>
    public void ReportDrops(string agentId, long normal, long critical, DateTimeOffset now, AtmEventFactory factory)
    {
        if (normal == 0 && critical == 0)
        {
            return;
        }

        metrics.Dropped(normal, critical);
        Admit(factory.Create(
            agentId,
            EventClass.Agent,
            EventTypes.EventsDropped,
            critical > 0 ? SeverityLevel.Major : SeverityLevel.Warning,
            now,
            attributes:
            [
                Kv.P("dropped_normal", normal.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Kv.P("dropped_critical", critical.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ]));
    }

    private void Admit(AtmEvent e)
    {
        if (!filter.Passes(e))
        {
            return;
        }

        var derived = new List<AtmEvent>();
        var enriched = correlation.Correlate(e, derived);
        if (!Commit(enriched))
        {
            return;
        }

        foreach (var d in derived)
        {
            metrics.Derived();
            if (filter.Passes(d))
            {
                Commit(d);
            }
        }
    }

    private bool Commit(AtmEvent e)
    {
        AtmEvent stamped;
        try
        {
            stamped = journal.Append(e);
        }
        catch (Exception ex)
        {
            metrics.JournalFailed();
            logger?.LogError(ex, "The event journal rejected event {EventId} ({Type} for {Atm}). The event is lost.", e.EventId, e.EventType, e.AtmId);
            return false;
        }

        metrics.Journaled(stamped.Sequence);
        bus.Publish(stamped);
        return true;
    }
}

/// <summary>The one background consumer. All ordering guarantees come from there being exactly one of it.</summary>
public sealed class EventProcessor(
    EventQueue queue,
    EventPipeline pipeline,
    IEventJournal journal,
    AtmEventFactory factory,
    EventProcessingOptions options,
    EventProcessingMetrics metrics,
    TimeProvider time,
    ILogger<EventProcessor>? logger = null) : BackgroundService
{
    private DateTimeOffset _lastRetention = DateTimeOffset.MinValue;
    private DateTimeOffset _lastFlush = DateTimeOffset.MinValue;
    private long _flushedSequence;

    public string AgentId { get; set; } = options.AgentId;

    /// <summary>When the loop last ran a round (our clock). A health check treats a long silence as a stalled engine.</summary>
    public DateTimeOffset LastActivityUtc => new(Interlocked.Read(ref _activityTicks), TimeSpan.Zero);

    /// <summary>True from the start of the loop until it ends.</summary>
    public bool IsRunning => Volatile.Read(ref _running);

    private long _activityTicks = DateTimeOffset.UtcNow.UtcTicks;
    private bool _running;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        metrics.QueueDepthProvider = () => queue.Depth;
        Volatile.Write(ref _running, true);
        Interlocked.Exchange(ref _activityTicks, time.GetUtcNow().UtcTicks);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await queue.WaitAsync(options.IdleTick, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                RunOnce();
            }
        }
        finally
        {
            Volatile.Write(ref _running, false);
            Finish();
        }
    }

    /// <summary>
    /// Stopping can race the start of the loop (a host that stops immediately may cancel the loop before it ever runs), so the final drain and
    /// flush are repeated here, after the loop has ended. Both are idempotent.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        Finish();
    }

    private void Finish()
    {
        metrics.QueueDepthProvider ??= () => queue.Depth;
        Drain();
        try
        {
            journal.Flush();
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Could not flush the event journal at shutdown.");
        }
    }

    /// <summary>One processing round: a bounded batch, then housekeeping. Public so tests and the shutdown drain can drive it directly.</summary>
    public int RunOnce()
    {
        var n = 0;
        while (n < options.MaxBatch && queue.TryDequeue(out var e))
        {
            n++;
            Safe(() => pipeline.Process(e), e);
        }

        var now = time.GetUtcNow();
        Interlocked.Exchange(ref _activityTicks, now.UtcTicks);
        var (dn, dc) = queue.TakeDropped();
        if (dn > 0 || dc > 0)
        {
            Safe(() => pipeline.ReportDrops(AgentId, dn, dc, now, factory), null);
        }

        if (n < options.MaxBatch)
        {
            Safe(() => pipeline.Tick(now), null);
            if (journal.LastSequence != _flushedSequence && now - _lastFlush >= options.JournalFsyncInterval)
            {
                // the journal syncs on append only when due, so a quiet period would leave the last events unsynced; close that window here
                _lastFlush = now;
                _flushedSequence = journal.LastSequence;
                Safe(journal.Flush, null);
            }

            if (now - _lastRetention >= options.RetentionInterval)
            {
                _lastRetention = now;
                Safe(() => journal.ApplyRetention(now), null);
            }
        }

        return n;
    }

    private void Drain()
    {
        var deadline = time.GetTimestamp();
        while (queue.Depth > 0 && time.GetElapsedTime(deadline) < options.DrainOnStopTimeout)
        {
            if (RunOnce() == 0)
            {
                break;
            }
        }
    }

    private void Safe(Action action, AtmEvent? e)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            metrics.Poison();
            logger?.LogError(ex, "Event processing failed for {Type} on {Atm}. The event is skipped; the engine continues.", e?.EventType, e?.AtmId);
        }
    }
}
