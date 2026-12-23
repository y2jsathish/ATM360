using Atm360.EventProcessing;
using Atm360.Monitoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Atm360.Devices;

namespace ATM.EventProcessing.Tests;

public class InMemoryJournalTests
{
    [Fact]
    public void Sequences_are_gap_free_and_reads_page_correctly()
    {
        using var h = new Harness();
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(i + 1, h.Journal.Append(h.Ev(sec: i)).Sequence);
        }

        var p = h.Journal.Read(3, 4);
        Assert.Equal([4L, 5, 6, 7], p.Events.Select(e => e.Sequence));
        Assert.False(p.HasGap);
        Assert.Equal(10, p.LastSequence);
        Assert.Empty(h.Journal.Read(10, 5).Events);
    }

    [Fact]
    public void Capacity_trims_the_oldest_and_a_read_from_before_them_reports_a_gap()
    {
        using var h = new Harness(journal: _ => new InMemoryEventJournal(20));
        for (var i = 0; i < 100; i++)
        {
            h.Journal.Append(h.Ev(sec: i));
        }

        var p = h.Journal.Read(0, 1000);
        Assert.True(p.HasGap);
        Assert.True(p.FirstAvailableSequence > 1);
        Assert.Equal(p.FirstAvailableSequence, p.Events[0].Sequence);
        Assert.Equal(100, p.Events[^1].Sequence);
        Assert.False(h.Journal.Read(p.FirstAvailableSequence - 1, 5).HasGap);
    }
}

public class FileJournalTests : IDisposable
{
    private readonly string _dir = Dirs.Temp();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private EventProcessingOptions Opts(Action<EventProcessingOptions>? c = null)
    {
        var o = new EventProcessingOptions { JournalDirectory = _dir, JournalFsyncInterval = TimeSpan.Zero };
        c?.Invoke(o);
        return o;
    }

    [Fact]
    public void Events_round_trip_with_every_field()
    {
        using var h = new Harness();
        var original = h.Ev(sec: 5, raw: 77, attrs: [new("detail", "jam")]) with
        {
            CorrelationKey = "ep:x",
            RootEventId = Guid.NewGuid(),
            DeviceState = DeviceState.HardwareError,
            DeviceTimeLocal = new DateTime(2026, 1, 1, 1, 2, 3, DateTimeKind.Unspecified),
        };
        using var j = new FileEventJournal(Opts());
        var stamped = j.Append(original);
        var back = Assert.Single(j.Read(0, 10).Events);
        Assert.Equal(stamped.Sequence, back.Sequence);
        Assert.Equal(original.EventId, back.EventId);
        Assert.Equal(original.AtmId, back.AtmId);
        Assert.Equal(original.EventType, back.EventType);
        Assert.Equal(original.Severity, back.Severity);
        Assert.Equal(original.OccurredUtc, back.OccurredUtc);
        Assert.Equal(77u, back.RawEventId);
        Assert.Equal("jam", back.Attribute("detail"));
        Assert.Equal("ep:x", back.CorrelationKey);
        Assert.Equal(original.RootEventId, back.RootEventId);
        Assert.Equal(DeviceState.HardwareError, back.DeviceState);
        Assert.Equal(original.DeviceTimeLocal, back.DeviceTimeLocal);
        Assert.Equal(DeviceClass.CashDispenser, back.DeviceClass);
        Assert.Equal(VendorType.NCR, back.Vendor);
    }

    [Fact]
    public async Task A_start_waits_for_a_segment_the_previous_process_still_holds_and_then_succeeds()
    {
        using var h = new Harness();
        using (var j = new FileEventJournal(Opts()))
        {
            j.Append(h.Ev(sec: 1));
        }

        var file = Directory.GetFiles(_dir).Single();
        var holder = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var release = Task.Run(async () =>
        {
            await Task.Delay(700);
            holder.Dispose();
        });

        using var j2 = new FileEventJournal(Opts());
        await release;
        Assert.Equal(1, j2.LastSequence);
        Assert.Equal(2, j2.Append(h.Ev(sec: 2)).Sequence);
    }

    [Fact]
    public void A_segment_that_stays_locked_fails_after_the_wait_with_the_original_error()
    {
        using var h = new Harness();
        using (var j = new FileEventJournal(Opts()))
        {
            j.Append(h.Ev(sec: 1));
        }

        var file = Directory.GetFiles(_dir).Single();
        var oldWindow = FileEventJournal.LockRetryWindow;
        FileEventJournal.LockRetryWindow = TimeSpan.FromMilliseconds(400);
        try
        {
            using var holder = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Throws<IOException>(() => new FileEventJournal(Opts()));
        }
        finally
        {
            FileEventJournal.LockRetryWindow = oldWindow;
        }
    }

    [Fact]
    public void Restart_continues_the_sequence_and_keeps_the_events()
    {
        using var h = new Harness();
        using (var j = new FileEventJournal(Opts()))
        {
            for (var i = 0; i < 5; i++)
            {
                j.Append(h.Ev(sec: i));
            }
        }

        using var j2 = new FileEventJournal(Opts());
        Assert.Equal(5, j2.LastSequence);
        Assert.Equal(6, j2.Append(h.Ev(sec: 9)).Sequence);
        Assert.Equal(6, j2.Read(0, 100).Events.Count);
    }

    [Fact]
    public void A_torn_final_line_is_cut_off_and_nothing_before_it_is_lost()
    {
        using var h = new Harness();
        using (var j = new FileEventJournal(Opts()))
        {
            for (var i = 0; i < 3; i++)
            {
                j.Append(h.Ev(sec: i));
            }
        }

        var file = Directory.GetFiles(_dir).Single();
        File.AppendAllText(file, "{\"Sequence\":4,\"EventId\":\"0f0f"); // power cut mid-write, no newline
        using var j2 = new FileEventJournal(Opts());
        Assert.Equal(3, j2.LastSequence);
        Assert.Equal(4, j2.Append(h.Ev(sec: 9)).Sequence);
        Assert.Equal([1L, 2, 3, 4], j2.Read(0, 100).Events.Select(e => e.Sequence));
    }

    [Fact]
    public void A_corrupt_complete_line_at_the_tail_is_also_truncated()
    {
        using var h = new Harness();
        using (var j = new FileEventJournal(Opts()))
        {
            j.Append(h.Ev());
            j.Append(h.Ev(sec: 1));
        }

        File.AppendAllText(Directory.GetFiles(_dir).Single(), "garbage not json\n");
        using var j2 = new FileEventJournal(Opts());
        Assert.Equal(2, j2.LastSequence);
        Assert.Equal(3, j2.Append(h.Ev(sec: 2)).Sequence);
        Assert.Equal(3, j2.Read(0, 100).Events.Count);
    }

    [Fact]
    public void Segments_roll_and_reads_span_them_and_seek_with_the_index()
    {
        using var h = new Harness();
        using var j = new FileEventJournal(Opts(o => o.JournalSegmentBytes = 20_000));
        for (var i = 0; i < 1500; i++)
        {
            j.Append(h.Ev(sec: i, raw: (uint)i));
        }

        Assert.True(j.SegmentCount > 3);
        var all = new List<AtmEvent>();
        long cursor = 0;
        while (true)
        {
            var p = j.Read(cursor, 200);
            if (p.Events.Count == 0)
            {
                break;
            }

            all.AddRange(p.Events);
            cursor = p.Events[^1].Sequence;
        }

        Assert.Equal(Enumerable.Range(1, 1500).Select(x => (long)x), all.Select(e => e.Sequence));
        var mid = j.Read(777, 3);
        Assert.Equal([778L, 779, 780], mid.Events.Select(e => e.Sequence));
    }

    [Fact]
    public void Retention_deletes_old_closed_segments_but_never_the_active_one()
    {
        using var h = new Harness();
        using var j = new FileEventJournal(Opts(o => { o.JournalSegmentBytes = 5_000; o.JournalRetention = TimeSpan.FromDays(1); }));
        for (var i = 0; i < 300; i++)
        {
            j.Append(h.Ev(sec: i));
        }

        var before = j.SegmentCount;
        Assert.True(before > 2);
        j.ApplyRetention(Harness.T0.AddDays(30));
        Assert.Equal(1, j.SegmentCount);
        var p = j.Read(0, 1000);
        Assert.True(p.HasGap);
        Assert.Equal(300, p.LastSequence);
        Assert.Equal(300, p.Events[^1].Sequence);
        Assert.Equal(301, j.Append(h.Ev(sec: 400)).Sequence);
    }

    [Fact]
    public void Retention_by_total_size_removes_oldest_first()
    {
        using var h = new Harness();
        using var j = new FileEventJournal(Opts(o => { o.JournalSegmentBytes = 5_000; o.JournalMaxTotalBytes = 12_000; }));
        for (var i = 0; i < 300; i++)
        {
            j.Append(h.Ev(sec: i));
        }

        j.ApplyRetention(Harness.T0.AddSeconds(300));
        Assert.True(Directory.GetFiles(_dir).Sum(f => new FileInfo(f).Length) <= 12_000 + 5_000);
        Assert.True(j.FirstSequence > 1);
        Assert.Equal(300, j.LastSequence);
    }

    [Fact]
    public void Directory_is_required()
    {
        Assert.Throws<InvalidOperationException>(() => new FileEventJournal(new EventProcessingOptions()));
    }
}

public class BusTests
{
    [Fact]
    public void Subscribers_see_only_matching_events_and_a_throwing_one_is_isolated()
    {
        using var h = new Harness();
        var seen = new List<AtmEvent>();
        h.Bus.Subscribe(new EventSubscriptionFilter { AtmId = "ATM2" }, seen.Add);
        h.Bus.Subscribe(EventSubscriptionFilter.Any, _ => throw new InvalidOperationException("bad subscriber"));
        h.Pipeline.Process(h.Ev(atm: "ATM1"));
        h.Pipeline.Process(h.Ev(atm: "ATM2", device: "IDC1"));
        Assert.Single(seen);
        Assert.Equal(2, h.Published.Count);
        Assert.Equal(2, h.Metrics.Snapshot().SubscriberFailures);
    }

    [Fact]
    public void Dispose_unsubscribes_and_observers_work()
    {
        using var h = new Harness();
        var n = 0;
        var d = h.Bus.Subscribe(EventSubscriptionFilter.Any, _ => n++);
        h.Pipeline.Process(h.Ev(device: "A"));
        d.Dispose();
        h.Pipeline.Process(h.Ev(device: "B"));
        Assert.Equal(1, n);
    }

    [Fact]
    public void Filter_by_class_type_and_minimum_severity()
    {
        var f = new EventSubscriptionFilter { Classes = new HashSet<EventClass> { EventClass.System }, EventTypes = new HashSet<string> { "X" }, MinSeverity = SeverityLevel.Minor };
        using var h = new Harness();
        Assert.True(f.Matches(h.Ev(type: "X", sev: SeverityLevel.Major)));
        Assert.False(f.Matches(h.Ev(type: "X", sev: SeverityLevel.Warning)));
        Assert.False(f.Matches(h.Ev(type: "Y", sev: SeverityLevel.Major)));
        Assert.False(f.Matches(h.Ev(type: "X", sev: SeverityLevel.Major, cls: EventClass.Agent)));
    }

    [Fact]
    public async Task A_live_reader_receives_events_and_drops_the_oldest_when_it_lags()
    {
        using var h = new Harness();
        using var r = h.Bus.OpenReader(capacity: 3);
        for (var i = 0; i < 10; i++)
        {
            h.Pipeline.Process(h.Ev(device: "D" + i, sev: SeverityLevel.Minor));
        }

        Assert.Equal(7, r.Dropped);
        var first = await r.ReadAsync();
        Assert.Equal(8, first!.Sequence);
    }

    [Fact]
    public async Task Reading_waits_for_the_next_event_and_ends_on_dispose()
    {
        using var h = new Harness();
        var r = h.Bus.OpenReader();
        var pending = r.ReadAsync().AsTask();
        await Task.Delay(30);
        Assert.False(pending.IsCompleted);
        h.Pipeline.Process(h.Ev());
        Assert.NotNull(await pending.WaitAsync(TimeSpan.FromSeconds(2)));
        var next = r.ReadAsync().AsTask();
        r.Dispose();
        Assert.Null(await next.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Replay_reader_serves_history_flagged_then_live_without_gap_or_duplicate()
    {
        using var h = new Harness();
        for (var i = 0; i < 5; i++)
        {
            h.Pipeline.Process(h.Ev(device: "D" + i, sev: SeverityLevel.Minor));
        }

        using var r = h.Bus.OpenReaderWithReplay(null, afterSequence: 2);
        h.Pipeline.Process(h.Ev(device: "live1", sev: SeverityLevel.Minor));
        h.Pipeline.Process(h.Ev(device: "live2", sev: SeverityLevel.Minor));
        var got = new List<AtmEvent>();
        for (var i = 0; i < 5; i++)
        {
            got.Add((await r.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)))!);
        }

        Assert.Equal([3L, 4, 5, 6, 7], got.Select(e => e.Sequence));
        Assert.Equal([true, true, true, false, false], got.Select(e => e.IsReplay));
        Assert.False(r.ReplayGap);
        Assert.False(r.TryRead(out _));
    }

    [Fact]
    public async Task Catch_up_is_exact_while_events_are_being_published_concurrently()
    {
        using var h = new Harness();
        const int total = 3000;
        var started = new ManualResetEventSlim();
        var publisher = Task.Run(() =>
        {
            for (var i = 0; i < total; i++)
            {
                h.Pipeline.Process(h.Ev(device: "D" + i, sec: i, sev: SeverityLevel.Minor));
                if (i == 200)
                {
                    started.Set();
                }
            }
        });
        started.Wait();
        using var r = h.Bus.OpenReaderWithReplay(null, 0, capacity: 10);
        var seqs = new List<long>();
        while (seqs.Count < total)
        {
            var e = await r.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            seqs.Add(e!.Sequence);
        }

        await publisher;
        Assert.Equal(Enumerable.Range(1, total).Select(x => (long)x), seqs);
        Assert.Equal(0, r.Dropped);
    }

    [Fact]
    public async Task Replay_from_before_the_retained_range_flags_the_gap_and_continues_from_what_exists()
    {
        using var h = new Harness(journal: _ => new InMemoryEventJournal(10));
        for (var i = 0; i < 50; i++)
        {
            h.Pipeline.Process(h.Ev(device: "D" + i, sev: SeverityLevel.Minor));
        }

        using var r = h.Bus.OpenReaderWithReplay(null, 0);
        var first = await r.ReadAsync();
        Assert.True(r.ReplayGap);
        Assert.True(first!.Sequence > 1);
        Assert.Equal(first.Sequence, r.FirstSequenceServed);
    }

    [Fact]
    public void Replay_needs_a_journal()
    {
        var bus = new EventBus(new EventProcessingMetrics(), new EventProcessingOptions());
        Assert.Throws<InvalidOperationException>(() => bus.OpenReaderWithReplay(null, 0));
    }

    [Fact]
    public async Task Replay_reader_filter_applies_to_history_and_live()
    {
        using var h = new Harness();
        h.Pipeline.Process(h.Ev(atm: "A", device: "x", sev: SeverityLevel.Minor));
        h.Pipeline.Process(h.Ev(atm: "B", device: "x", sev: SeverityLevel.Minor));
        using var r = h.Bus.OpenReaderWithReplay(new EventSubscriptionFilter { AtmId = "B" }, 0);
        h.Pipeline.Process(h.Ev(atm: "A", device: "y", sev: SeverityLevel.Minor));
        h.Pipeline.Process(h.Ev(atm: "B", device: "y", sev: SeverityLevel.Minor));
        var a = await r.ReadAsync();
        var b = await r.ReadAsync();
        Assert.Equal([2L, 4], new[] { a!.Sequence, b!.Sequence });
    }
}

public class ReplayServiceTests
{
    [Fact]
    public async Task Replay_streams_filtered_events_marked_as_replay_without_touching_the_live_bus()
    {
        using var h = new Harness();
        for (var i = 0; i < 20; i++)
        {
            h.Pipeline.Process(h.Ev(atm: i % 2 == 0 ? "A" : "B", device: "D" + i, sev: SeverityLevel.Minor));
        }

        var liveCount = h.Published.Count;
        var svc = new EventReplayService(h.Journal, h.Options);
        var got = new List<AtmEvent>();
        var result = await svc.ReplayAsync(new EventSubscriptionFilter { AtmId = "A" }, 4, (e, _) => { got.Add(e); return ValueTask.CompletedTask; }, throughSequence: 15);
        Assert.Equal([5L, 7, 9, 11, 13, 15], got.Select(e => e.Sequence).Where(s => s % 2 == 1));
        Assert.All(got, e => Assert.True(e.IsReplay));
        Assert.All(got, e => Assert.Equal("A", e.AtmId));
        Assert.Equal(got.Count, result.Count);
        Assert.Equal(liveCount, h.Published.Count);
        Assert.All(h.Published, e => Assert.False(e.IsReplay));
    }

    [Fact]
    public async Task Replay_pages_through_more_events_than_one_page_and_reports_gaps()
    {
        using var h = new Harness(o => o.ReplayPageSize = 7, _ => new InMemoryEventJournal(30));
        for (var i = 0; i < 100; i++)
        {
            h.Pipeline.Process(h.Ev(device: "D" + i, sev: SeverityLevel.Minor));
        }

        var svc = new EventReplayService(h.Journal, h.Options);
        var seqs = new List<long>();
        var result = await svc.ReplayAsync(null, 0, (e, _) => { seqs.Add(e.Sequence); return ValueTask.CompletedTask; });
        Assert.True(result.HasGap);
        Assert.Equal(100, result.LastSequence);
        Assert.Equal(seqs.Count, result.Count);
        Assert.Equal(seqs.Select(x => x), Enumerable.Range((int)seqs[0], seqs.Count).Select(x => (long)x));
    }

    [Fact]
    public async Task Replay_honours_cancellation()
    {
        using var h = new Harness();
        h.Pipeline.Process(h.Ev());
        var svc = new EventReplayService(h.Journal, h.Options);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.ReplayAsync(null, 0, (_, _) => ValueTask.CompletedTask, ct: cts.Token));
    }
}

public class ProcessorTests
{
    [Fact]
    public void Events_flow_through_in_priority_then_arrival_order_with_gap_free_sequences()
    {
        using var h = new Harness();
        h.Queue.Submit(h.Ev(device: "a", sev: SeverityLevel.Warning, type: "w1"));
        h.Queue.Submit(h.Ev(device: "b", sev: SeverityLevel.Major, type: "m1"));
        h.Queue.Submit(h.Ev(device: "c", sev: SeverityLevel.Warning, type: "w2"));
        h.Processor.RunOnce();
        Assert.Equal(["m1", "w1", "w2"], h.Published.Where(e => !EventTypes.IsMeta(e.EventType)).Select(e => e.EventType));
        Assert.Equal(Enumerable.Range(1, h.Published.Count).Select(x => (long)x), h.Published.Select(e => e.Sequence));
    }

    [Fact]
    public void A_failing_journal_write_is_counted_and_does_not_stop_later_events()
    {
        using var h = new Harness(journal: _ => new FlakyJournal());
        h.Queue.Submit(h.Ev(type: "bad", device: "a", sev: SeverityLevel.Minor));
        h.Queue.Submit(h.Ev(type: "good", device: "b", sev: SeverityLevel.Minor));
        h.Processor.RunOnce();
        Assert.Equal(1, h.Metrics.Snapshot().JournalFailures);
        Assert.Equal(["good"], h.Published.Select(e => e.EventType));
    }

    [Fact]
    public void A_throwing_stage_is_a_poison_event_and_the_engine_continues()
    {
        using var h = new Harness();
        h.Queue.Submit(h.Ev(device: "a", type: "first"));
        h.Queue.Submit(h.Ev(device: "b", type: "second"));
        h.Options.FilterRules.Add(null!); // a broken rule makes the filter throw
        h.Processor.RunOnce();
        Assert.Equal(2, h.Metrics.Snapshot().PoisonEvents);
        h.Options.FilterRules.Clear();
        h.Queue.Submit(h.Ev(device: "c", type: "third"));
        h.Processor.RunOnce();
        Assert.Equal(["third"], h.Published.Select(e => e.EventType));
    }

    [Fact]
    public void Queue_overflow_is_reported_as_an_event_in_the_stream()
    {
        using var h = new Harness(o => { o.NormalQueueCapacity = 2; o.CriticalQueueCapacity = 2; });
        for (var i = 0; i < 6; i++)
        {
            h.Queue.Submit(h.Ev(device: "n" + i, sev: SeverityLevel.Warning, type: "t" + i));
        }

        for (var i = 0; i < 5; i++)
        {
            h.Queue.Submit(h.Ev(device: "c" + i, sev: SeverityLevel.Critical, type: "c" + i));
        }

        h.Processor.AgentId = "AGENT-1";
        h.Processor.RunOnce();
        var drop = Assert.Single(h.Published, e => e.EventType == EventTypes.EventsDropped);
        Assert.Equal("4", drop.Attribute("dropped_normal"));
        Assert.Equal("3", drop.Attribute("dropped_critical"));
        Assert.Equal(SeverityLevel.Major, drop.Severity);
        Assert.Equal("AGENT-1", drop.AtmId);
        h.Processor.RunOnce();
        Assert.Single(h.Published, e => e.EventType == EventTypes.EventsDropped);
    }

    [Fact]
    public void Idle_ticks_flush_dedup_summaries_and_run_retention()
    {
        using var h = new Harness();
        h.Queue.Submit(h.Ev(sec: 0, raw: 1));
        h.Queue.Submit(h.Ev(sec: 0.1, raw: 1));
        h.Processor.RunOnce();
        Assert.DoesNotContain(h.Published, e => e.EventType == EventTypes.EventsSuppressed);
        h.Time.Advance(TimeSpan.FromMinutes(1));
        h.Processor.RunOnce();
        Assert.Contains(h.Published, e => e.EventType == EventTypes.EventsSuppressed);
    }

    [Fact]
    public async Task The_hosted_loop_processes_events_and_drains_the_queue_on_stop()
    {
        using var h = new Harness();
        await h.Processor.StartAsync(CancellationToken.None);
        for (var i = 0; i < 200; i++)
        {
            h.Queue.Submit(h.Ev(device: "D" + i, sev: SeverityLevel.Warning));
        }

        await h.Processor.StopAsync(CancellationToken.None);
        Assert.Equal(0, h.Queue.Depth);
        Assert.Equal(200, h.Published.Count(e => e.EventType == EventTypes.HardwareError));
        Assert.Equal(h.Journal.LastSequence, h.Published.Max(e => e.Sequence));
    }

    [Fact]
    public void Filtered_events_do_not_reach_the_journal()
    {
        using var h = new Harness();
        h.Pipeline.Process(h.Ev(cls: EventClass.User, sev: SeverityLevel.Info, type: EventTypes.UserEvent));
        Assert.Empty(h.Published);
        Assert.Equal(0, h.Journal.LastSequence);
    }

    [Fact]
    public void A_quiet_period_still_syncs_the_last_events_to_disk()
    {
        var counting = new CountingJournal();
        using var h = new Harness(journal: _ => counting);
        h.Queue.Submit(h.Ev());
        h.Processor.RunOnce();
        Assert.Equal(1, counting.Flushes);
        h.Processor.RunOnce();
        Assert.Equal(1, counting.Flushes); // nothing new, nothing to sync
        h.Time.Advance(TimeSpan.FromSeconds(5));
        h.Queue.Submit(h.Ev(device: "other"));
        h.Processor.RunOnce();
        Assert.Equal(2, counting.Flushes);
    }

    private sealed class CountingJournal : IEventJournal
    {
        private readonly InMemoryEventJournal _inner = new();

        public int Flushes { get; private set; }

        public long LastSequence => _inner.LastSequence;

        public long FirstSequence => _inner.FirstSequence;

        public AtmEvent Append(AtmEvent e) => _inner.Append(e);

        public JournalPage Read(long afterSequence, int max) => _inner.Read(afterSequence, max);

        public void ApplyRetention(DateTimeOffset now)
        {
        }

        public void Flush() => Flushes++;

        public void Dispose() => _inner.Dispose();
    }

    private sealed class FlakyJournal : IEventJournal
    {
        private readonly InMemoryEventJournal _inner = new();

        public long LastSequence => _inner.LastSequence;

        public long FirstSequence => _inner.FirstSequence;

        public AtmEvent Append(AtmEvent e) => e.EventType == "bad" ? throw new IOException("disk full") : _inner.Append(e);

        public JournalPage Read(long afterSequence, int max) => _inner.Read(afterSequence, max);

        public void ApplyRetention(DateTimeOffset now) => _inner.ApplyRetention(now);

        public void Flush() => _inner.Flush();

        public void Dispose() => _inner.Dispose();
    }
}

public class DependencyInjectionTests
{
    [Fact]
    public void Engine_resolves_and_is_wired_into_the_device_layer()
    {
        var cache = new DeviceStateCache(new DeviceHealthCalculator(), _ => TimeSpan.FromMinutes(5));
        var tracker = new AtmStateTracker(cache, new AtmStateAggregator(new MonitoringOptions()));
        var services = new ServiceCollection();
        services.AddSingleton<IDeviceStateReader>(cache);
        services.AddSingleton<IAtmStateReader>(tracker);
        services.AddAtm360EventProcessing(o => o.InMemoryJournalCapacity = 100);
        using var sp = services.BuildServiceProvider();

        Assert.IsType<EventIngestor>(Assert.Single(sp.GetServices<IDeviceNotificationSink>()));
        Assert.Same(sp.GetRequiredService<EventBus>(), sp.GetRequiredService<IEventBus>());
        Assert.Same(sp.GetRequiredService<EventQueue>(), sp.GetRequiredService<IEventSubmitter>());
        Assert.IsType<InMemoryEventJournal>(sp.GetRequiredService<IEventJournal>());
        Assert.NotNull(sp.GetRequiredService<IEventReplayService>());
        var hosted = sp.GetServices<IHostedService>().Select(x => x.GetType()).ToList();
        Assert.Contains(typeof(EventProcessor), hosted);
        Assert.Contains(typeof(MonitoringEventSource), hosted);
    }

    [Fact]
    public void A_journal_directory_selects_the_file_journal()
    {
        var dir = Dirs.Temp();
        try
        {
            var services = new ServiceCollection();
            services.AddAtm360EventProcessing(o => o.JournalDirectory = dir);
            using var sp = services.BuildServiceProvider();
            Assert.IsType<FileEventJournal>(sp.GetRequiredService<IEventJournal>());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Device_notification_reaches_the_bus_end_to_end()
    {
        var cache = new DeviceStateCache(new DeviceHealthCalculator(), _ => TimeSpan.FromMinutes(5));
        var services = new ServiceCollection();
        services.AddSingleton<IDeviceStateReader>(cache);
        services.AddSingleton<IAtmStateReader>(new AtmStateTracker(cache, new AtmStateAggregator(new MonitoringOptions())));
        services.AddAtm360EventProcessing();
        using var sp = services.BuildServiceProvider();
        var processor = sp.GetServices<IHostedService>().OfType<EventProcessor>().Single();
        var sink = sp.GetRequiredService<IDeviceNotificationSink>();
        var reader = sp.GetRequiredService<IEventBus>().OpenReader();
        await processor.StartAsync(CancellationToken.None);
        sink.OnNotification(
            new DeviceDescriptor { DeviceId = "CDM1", AtmId = "ATM1", DeviceClass = DeviceClass.CashDispenser, LogicalName = "x" },
            ClassifierTests.N(DeviceNotificationKind.FraudAttempt, 9) with { ObservedUtc = DateTimeOffset.UtcNow });
        var e = await reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await processor.StopAsync(CancellationToken.None);
        Assert.Equal(EventTypes.FraudAttempt, e!.EventType);
        Assert.Equal(SeverityLevel.Critical, e.Severity);
        Assert.Equal(1, e.Sequence);
    }
}
