namespace Atm360.EventProcessing;

public sealed record EventProcessingMetricsSnapshot(
    long Received,
    long IngestFailures,
    long Deduplicated,
    long SummariesEmitted,
    long FilteredOut,
    long FilterGuardOverrides,
    long DroppedNormal,
    long DroppedCritical,
    long Correlated,
    long Derived,
    long Journaled,
    long JournalFailures,
    long Published,
    long PoisonEvents,
    long SubscriberFailures,
    long LastSequence,
    int QueueDepth);

/// <summary>Counters for the engine. Cheap enough to update on every event; exposed to the health endpoint in a later phase.</summary>
public sealed class EventProcessingMetrics
{
    private long _received, _ingestFailures, _deduplicated, _summaries, _filteredOut, _guard, _droppedNormal, _droppedCritical,
        _correlated, _derived, _journaled, _journalFailures, _published, _poison, _subscriberFailures, _lastSequence;

    public Func<int>? QueueDepthProvider { get; set; }

    public void Received() => Interlocked.Increment(ref _received);

    public void IngestFailed() => Interlocked.Increment(ref _ingestFailures);

    public void Deduplicated() => Interlocked.Increment(ref _deduplicated);

    public void SummaryEmitted() => Interlocked.Increment(ref _summaries);

    public void FilteredOut() => Interlocked.Increment(ref _filteredOut);

    public void GuardOverride() => Interlocked.Increment(ref _guard);

    public void Dropped(long normal, long critical)
    {
        Interlocked.Add(ref _droppedNormal, normal);
        Interlocked.Add(ref _droppedCritical, critical);
    }

    public void Correlated() => Interlocked.Increment(ref _correlated);

    public void Derived() => Interlocked.Increment(ref _derived);

    public void Journaled(long sequence)
    {
        Interlocked.Increment(ref _journaled);
        Interlocked.Exchange(ref _lastSequence, sequence);
    }

    public void JournalFailed() => Interlocked.Increment(ref _journalFailures);

    public void Published() => Interlocked.Increment(ref _published);

    public void Poison() => Interlocked.Increment(ref _poison);

    public void SubscriberFailed() => Interlocked.Increment(ref _subscriberFailures);

    public EventProcessingMetricsSnapshot Snapshot() => new(
        Interlocked.Read(ref _received), Interlocked.Read(ref _ingestFailures), Interlocked.Read(ref _deduplicated), Interlocked.Read(ref _summaries),
        Interlocked.Read(ref _filteredOut), Interlocked.Read(ref _guard), Interlocked.Read(ref _droppedNormal), Interlocked.Read(ref _droppedCritical),
        Interlocked.Read(ref _correlated), Interlocked.Read(ref _derived), Interlocked.Read(ref _journaled), Interlocked.Read(ref _journalFailures),
        Interlocked.Read(ref _published), Interlocked.Read(ref _poison), Interlocked.Read(ref _subscriberFailures), Interlocked.Read(ref _lastSequence),
        QueueDepthProvider?.Invoke() ?? 0);
}
