using Atm360.Xfs;
using Atm360.Xfs.Events;

namespace XfsTests;

public class DispatcherTests
{
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static XfsUserEvent User(long n) => new()
    {
        ServiceHandle = 1, ServiceClass = XfsServiceClass.Cdm, EventClass = XfsEventClass.User, EventId = (uint)n, ReceivedUtc = DateTimeOffset.UtcNow,
    };

    private static XfsSystemEvent Sys(long n) => new()
    {
        ServiceHandle = 1, ServiceClass = XfsServiceClass.Cdm, EventClass = XfsEventClass.System, EventId = (uint)n, ReceivedUtc = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task Statistics_report_when_the_last_event_arrived_and_nothing_before_the_first()
    {
        var clock = new FixedTime(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var d = new XfsEventDispatcher(timeProvider: clock);
        Assert.Null(d.GetStatistics().LastEventUtc); // nothing received: the agent must not claim an event time
        clock.Now = clock.Now.AddSeconds(5);
        Assert.True(d.TryEnqueue(User(1)));
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 5, TimeSpan.Zero), d.GetStatistics().LastEventUtc);
    }

    [Fact]
    public async Task Subscribers_receive_events_in_order_and_filters_apply()
    {
        await using var d = new XfsEventDispatcher();
        var all = new List<uint>();
        var sysOnly = new List<uint>();
        using var s1 = d.Subscribe(XfsEventFilter.Any, e => { lock (all) { all.Add(e.EventId); } });
        using var s2 = d.Subscribe(new XfsEventFilter { Classes = XfsEventClass.System }, e => { lock (sysOnly) { sysOnly.Add(e.EventId); } });

        for (var i = 1; i <= 20; i++)
        {
            Assert.True(d.TryEnqueue(i % 2 == 0 ? Sys(i) : User(i)));
        }

        Assert.True(await Wait.UntilAsync(() => { lock (all) { return all.Count == 20; } }));
        // critical and normal queues are drained by priority, so cross-class order is not guaranteed; per class it is
        lock (all)
        {
            Assert.Equal(Enumerable.Range(1, 20).Where(i => i % 2 == 0).Select(i => (uint)i), all.Where(i => i % 2 == 0));
            Assert.Equal(Enumerable.Range(1, 20).Where(i => i % 2 == 1).Select(i => (uint)i), all.Where(i => i % 2 == 1));
        }

        Assert.True(await Wait.UntilAsync(() => { lock (sysOnly) { return sysOnly.Count == 10; } }));
    }

    [Fact]
    public async Task Sequence_numbers_are_assigned_monotonically()
    {
        await using var d = new XfsEventDispatcher();
        var seen = new List<long>();
        using var s = d.Subscribe(XfsEventFilter.Any, e => { lock (seen) { seen.Add(e.Sequence); } });
        for (var i = 0; i < 50; i++)
        {
            d.TryEnqueue(User(i));
        }

        Assert.True(await Wait.UntilAsync(() => { lock (seen) { return seen.Count == 50; } }));
        lock (seen)
        {
            Assert.Equal(seen.OrderBy(x => x), seen);
            Assert.Equal(50, seen.Distinct().Count());
        }
    }

    [Fact]
    public async Task A_throwing_subscriber_does_not_affect_others()
    {
        await using var d = new XfsEventDispatcher();
        var good = 0;
        using var bad = d.Subscribe(XfsEventFilter.Any, _ => throw new InvalidOperationException("boom"));
        using var ok = d.Subscribe(XfsEventFilter.Any, _ => Interlocked.Increment(ref good));
        for (var i = 0; i < 5; i++)
        {
            d.TryEnqueue(User(i));
        }

        Assert.True(await Wait.UntilAsync(() => Volatile.Read(ref good) == 5));
    }

    [Fact]
    public async Task Normal_events_are_dropped_oldest_first_when_full_and_a_diagnostic_is_published()
    {
        await using var d = new XfsEventDispatcher(new XfsEventDispatcherOptions { NormalQueueCapacity = 5, DropReportInterval = TimeSpan.FromMilliseconds(30) });
        var gate = new ManualResetEventSlim(false);
        var got = new List<XfsEvent>();
        using var s = d.Subscribe(XfsEventFilter.Any, e =>
        {
            gate.Wait(TimeSpan.FromSeconds(5));
            lock (got) { got.Add(e); }
        });

        for (var i = 0; i < 100; i++)
        {
            d.TryEnqueue(User(i));
        }

        Assert.True(d.GetStatistics().DroppedNormal > 0);
        gate.Set();
        Assert.True(await Wait.UntilAsync(() => { lock (got) { return got.Any(e => e is XfsDiagnosticEvent { Kind: XfsDiagnosticKind.EventsDropped }); } }));
        lock (got)
        {
            var users = got.OfType<XfsUserEvent>().ToList();
            Assert.True(users.Count < 100);
            Assert.Equal(99u, users[^1].EventId); // newest survives
        }
    }

    [Fact]
    public async Task Critical_events_are_prioritised_over_a_normal_backlog()
    {
        await using var d = new XfsEventDispatcher();
        var gate = new ManualResetEventSlim(false);
        var order = new List<uint>();
        using var s = d.Subscribe(XfsEventFilter.Any, e =>
        {
            gate.Wait(TimeSpan.FromSeconds(5));
            lock (order) { order.Add(e.EventId); }
        });

        d.TryEnqueue(User(1)); // picked up and blocks the loop
        await Wait.UntilAsync(() => d.GetStatistics().QueueDepth == 0);
        for (var i = 2; i <= 6; i++)
        {
            d.TryEnqueue(User(i));
        }

        d.TryEnqueue(Sys(100));
        gate.Set();
        Assert.True(await Wait.UntilAsync(() => { lock (order) { return order.Count == 7; } }));
        lock (order)
        {
            Assert.Equal(100u, order[1]); // the system event jumps ahead of queued user events
        }
    }

    [Fact]
    public async Task Critical_overflow_is_counted_and_reported_never_silent()
    {
        await using var d = new XfsEventDispatcher(new XfsEventDispatcherOptions { CriticalQueueCapacity = 2, DropReportInterval = TimeSpan.FromMilliseconds(30) });
        var gate = new ManualResetEventSlim(false);
        using var s = d.Subscribe(XfsEventFilter.Any, _ => gate.Wait(TimeSpan.FromSeconds(5)));
        d.TryEnqueue(Sys(1));
        await Wait.UntilAsync(() => d.GetStatistics().QueueDepth == 0);

        var accepted = Enumerable.Range(2, 10).Count(i => d.TryEnqueue(Sys(i)));

        Assert.True(accepted < 10);
        Assert.True(d.GetStatistics().CriticalOverflow > 0);
        gate.Set();
    }

    [Fact]
    public async Task Reader_receives_matching_events_and_completes_on_dispose()
    {
        var d = new XfsEventDispatcher();
        using var reader = d.OpenReader(new XfsEventFilter { Classes = XfsEventClass.System }, 16);
        d.TryEnqueue(User(1));
        d.TryEnqueue(Sys(2));

        var first = await reader.Reader.ReadAsync();
        Assert.Equal(2u, first.EventId);

        await d.DisposeAsync();
        Assert.False(d.TryEnqueue(User(3)));
    }

    [Fact]
    public async Task Disposing_the_subscription_stops_delivery_and_dispose_is_idempotent()
    {
        var d = new XfsEventDispatcher();
        var n = 0;
        var sub = d.Subscribe(XfsEventFilter.Any, _ => Interlocked.Increment(ref n));
        d.TryEnqueue(User(1));
        Assert.True(await Wait.UntilAsync(() => Volatile.Read(ref n) == 1));
        sub.Dispose();
        d.TryEnqueue(User(2));
        await Task.Delay(100);
        Assert.Equal(1, n);
        await d.DisposeAsync();
        await d.DisposeAsync();
    }
}
