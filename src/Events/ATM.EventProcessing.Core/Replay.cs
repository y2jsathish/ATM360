using System.Runtime.CompilerServices;

namespace Atm360.EventProcessing;

public sealed record ReplayResult(long Count, long LastSequence, bool HasGap, long FirstAvailableSequence);

/// <summary>
/// Batch replay from the journal. Used to rebuild a read model, re-run a failed SQL write, or re-evaluate alert rules after a rule change.
/// Replayed copies carry IsReplay = true so consumers can tell them from live traffic (an alert engine must not page again for a replayed
/// fault). Replay never touches the live bus.
/// </summary>
public interface IEventReplayService
{
    IAsyncEnumerable<AtmEvent> ReadAsync(EventSubscriptionFilter? filter, long afterSequence, long? throughSequence = null, CancellationToken ct = default);

    Task<ReplayResult> ReplayAsync(EventSubscriptionFilter? filter, long afterSequence, Func<AtmEvent, CancellationToken, ValueTask> handler, long? throughSequence = null, CancellationToken ct = default);
}

public sealed class EventReplayService(IEventJournal journal, EventProcessingOptions options) : IEventReplayService
{
    public async IAsyncEnumerable<AtmEvent> ReadAsync(EventSubscriptionFilter? filter, long afterSequence, long? throughSequence = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        filter ??= EventSubscriptionFilter.Any;
        var cursor = Math.Max(0, afterSequence);
        var through = throughSequence ?? long.MaxValue;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = await Task.Run(() => journal.Read(cursor, options.ReplayPageSize), ct).ConfigureAwait(false);
            if (page.Events.Count == 0)
            {
                yield break;
            }

            foreach (var e in page.Events)
            {
                if (e.Sequence > through)
                {
                    yield break;
                }

                cursor = e.Sequence;
                if (filter.Matches(e))
                {
                    yield return e with { IsReplay = true };
                }
            }
        }
    }

    public async Task<ReplayResult> ReplayAsync(EventSubscriptionFilter? filter, long afterSequence, Func<AtmEvent, CancellationToken, ValueTask> handler, long? throughSequence = null, CancellationToken ct = default)
    {
        var first = journal.Read(Math.Max(0, afterSequence), 0);
        long count = 0;
        var last = Math.Max(0, afterSequence);
        await foreach (var e in ReadAsync(filter, afterSequence, throughSequence, ct).ConfigureAwait(false))
        {
            await handler(e, ct).ConfigureAwait(false);
            count++;
            last = e.Sequence;
        }

        return new ReplayResult(count, last, first.HasGap, first.FirstAvailableSequence);
    }
}
