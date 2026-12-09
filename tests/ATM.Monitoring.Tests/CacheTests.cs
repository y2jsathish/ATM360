using Atm360.Devices;
using Atm360.Monitoring;

namespace MonitoringTests;

public class CacheTests
{
    private static readonly DeviceDescriptor Card = S.Desc("card", DeviceClass.CardReader);

    [Fact]
    public void Register_creates_a_connecting_entry_and_duplicates_are_refused()
    {
        var cache = S.Cache();
        var e = cache.Register(Card);
        Assert.Equal(DeviceLinkState.Connecting, e.Link);
        Assert.Null(e.Status);
        Assert.Equal(HealthState.Unknown, e.HealthState);
        Assert.Throws<InvalidOperationException>(() => cache.Register(Card));
        Assert.Equal("ATM1", e.AtmId);
        Assert.Equal("solo", new DeviceStateEntry { Descriptor = new DeviceDescriptor { DeviceId = "solo", DeviceClass = DeviceClass.Siu, LogicalName = "x" }, RegisteredUtc = S.T0 }.AtmId);
    }

    [Fact]
    public void First_status_publishes_state_conditions_health_and_link_changes()
    {
        var cache = S.Cache();
        var seen = new Collector<DeviceStateChange>();
        cache.Changes.Subscribe(seen);
        cache.Register(Card);

        var change = cache.ApplyStatus("card", S.Card(DeviceState.Online, null, DeviceSignal.PaperLow))!;

        Assert.Equal(DeviceChangeKinds.State | DeviceChangeKinds.Conditions | DeviceChangeKinds.HealthBand | DeviceChangeKinds.Link, change.Kinds);
        Assert.Equal([MonitoredCondition.Online, MonitoredCondition.PaperLow], change.Raised);
        Assert.Equal(DeviceLinkState.Connected, change.Current.Link);
        Assert.Equal(HealthState.Healthy, change.Current.HealthState);
        Assert.Equal(2, seen.Items.Count); // registered + first status
    }

    [Fact]
    public void An_identical_status_changes_nothing_and_publishes_nothing_but_still_counts_as_a_success()
    {
        var time = new ManualTime(S.T0);
        var cache = S.Cache(time);
        cache.Register(Card);
        cache.ApplyStatus("card", S.Card());
        var seen = new Collector<DeviceStateChange>();
        cache.Changes.Subscribe(seen);
        time.Advance(TimeSpan.FromSeconds(10));

        Assert.Null(cache.ApplyStatus("card", S.Card(at: S.T0.AddSeconds(10))));

        Assert.Empty(seen.Items);
        cache.TryGet("card", out var e);
        Assert.Equal(S.T0.AddSeconds(10), e.LastSuccessUtc);
    }

    [Fact]
    public void Condition_raise_and_clear_are_reported_separately()
    {
        var cache = S.Cache();
        cache.Register(Card);
        cache.ApplyStatus("card", S.Card(DeviceState.Online, S.T0, DeviceSignal.MediaJam));

        var change = cache.ApplyStatus("card", S.Card(DeviceState.HardwareError, S.T0.AddSeconds(1)))!;

        Assert.Contains(MonitoredCondition.HardwareError, change.Raised);
        Assert.Contains(MonitoredCondition.MechanicalError, change.Cleared);
        Assert.Contains(MonitoredCondition.Online, change.Cleared);
        Assert.True(change.Kinds.HasFlag(DeviceChangeKinds.State));
    }

    [Fact]
    public void An_older_status_never_overwrites_a_newer_one()
    {
        var cache = S.Cache();
        cache.Register(Card);
        cache.ApplyStatus("card", S.Card(DeviceState.Online, S.T0.AddMinutes(5)));

        var change = cache.ApplyStatus("card", S.Card(DeviceState.HardwareError, S.T0));

        Assert.Null(change);
        cache.TryGet("card", out var e);
        Assert.Equal(DeviceState.Online, e.Status!.State);
        Assert.Equal(1, cache.OutOfOrderIgnored);
    }

    [Fact]
    public void Failures_are_counted_and_a_success_resets_them()
    {
        var cache = S.Cache();
        cache.Register(Card);
        cache.ApplyFailure("card", DeviceLinkState.Recovering, "timeout");
        cache.ApplyFailure("card", DeviceLinkState.Recovering, "timeout");
        cache.TryGet("card", out var e);
        Assert.Equal(2, e.ConsecutiveFailures);
        Assert.Equal("timeout", e.LastError);

        cache.ApplyStatus("card", S.Card());
        cache.TryGet("card", out e);
        Assert.Equal(0, e.ConsecutiveFailures);
        Assert.Null(e.LastError);
    }

    [Fact]
    public void Unreachable_link_adds_the_unreachable_condition_and_clears_when_the_device_returns()
    {
        var cache = S.Cache();
        cache.Register(Card);
        var down = cache.ApplyFailure("card", DeviceLinkState.Unreachable, "gone")!;
        Assert.Contains(MonitoredCondition.Unreachable, down.Raised);
        Assert.Contains("gone", down.Current.Findings.Single(f => f.Condition == MonitoredCondition.Unreachable).Detail);

        var up = cache.ApplyStatus("card", S.Card())!;
        Assert.Contains(MonitoredCondition.Unreachable, up.Cleared);
    }

    [Fact]
    public void Misconfigured_link_is_a_warning_not_unreachable()
    {
        var cache = S.Cache();
        cache.Register(Card);
        var change = cache.ApplyFailure("card", DeviceLinkState.Misconfigured, "service not found")!;
        Assert.Contains(MonitoredCondition.Warning, change.Raised);
        Assert.DoesNotContain(MonitoredCondition.Unreachable, change.Raised);
    }

    [Fact]
    public void Sweep_marks_old_statuses_stale_removes_online_and_the_score_and_adds_unreachable()
    {
        var time = new ManualTime(S.T0);
        var cache = S.Cache(time, _ => TimeSpan.FromSeconds(30));
        cache.Register(Card);
        cache.ApplyStatus("card", S.Card(DeviceState.Online, S.T0, DeviceSignal.MediaJam));

        time.Advance(TimeSpan.FromSeconds(20));
        Assert.Empty(cache.Sweep());

        time.Advance(TimeSpan.FromSeconds(11));
        var changes = cache.Sweep();
        var change = Assert.Single(changes);
        Assert.True(change.Current.IsStale);
        Assert.Null(change.Current.Health);
        Assert.Equal(HealthState.Unknown, change.Current.HealthState);
        Assert.False(change.Current.Has(MonitoredCondition.Online));
        Assert.True(change.Current.Has(MonitoredCondition.MechanicalError)); // last known problem stays visible
        Assert.True(change.Current.Has(MonitoredCondition.Unreachable));
        Assert.True(change.Kinds.HasFlag(DeviceChangeKinds.Staleness));

        Assert.Empty(cache.Sweep()); // idempotent

        var recovered = cache.ApplyStatus("card", S.Card(DeviceState.Online, S.T0.AddSeconds(40)))!;
        Assert.False(recovered.Current.IsStale);
        Assert.Contains(MonitoredCondition.Unreachable, recovered.Cleared);
    }

    [Fact]
    public void Entries_that_never_reported_are_not_marked_stale()
    {
        var time = new ManualTime(S.T0);
        var cache = S.Cache(time);
        cache.Register(Card);
        time.Advance(TimeSpan.FromHours(1));
        Assert.Empty(cache.Sweep());
    }

    [Fact]
    public void Versions_increase_and_remove_reports_what_was_cleared()
    {
        var cache = S.Cache();
        cache.Register(Card);
        cache.TryGet("card", out var v1);
        cache.ApplyStatus("card", S.Card());
        cache.TryGet("card", out var v2);
        Assert.True(v2.Version > v1.Version);

        var seen = new Collector<DeviceStateChange>();
        cache.Changes.Subscribe(seen);
        Assert.True(cache.Remove("card"));
        Assert.False(cache.Remove("card"));
        Assert.Equal(DeviceChangeKinds.Removed, seen.Items.Single().Kinds);
        Assert.False(cache.TryGet("card", out _));
    }

    [Fact]
    public void Unknown_devices_are_ignored_and_a_throwing_subscriber_does_not_break_the_cache()
    {
        var cache = S.Cache();
        Assert.Null(cache.ApplyStatus("nope", S.Card()));
        Assert.Null(cache.ApplyFailure("nope", DeviceLinkState.Recovering, "x"));
        cache.Changes.Subscribe(new Thrower());
        cache.Register(Card);
        Assert.NotNull(cache.ApplyStatus("card", S.Card()));
    }

    [Fact]
    public void GetByAtm_groups_devices()
    {
        var cache = S.Cache();
        cache.Register(S.Desc("a1", DeviceClass.CardReader, "A"));
        cache.Register(S.Desc("a2", DeviceClass.Siu, "A"));
        cache.Register(S.Desc("b1", DeviceClass.Siu, "B"));
        Assert.Equal(2, cache.GetByAtm("A").Count);
        Assert.Single(cache.GetByAtm("B"));
        Assert.Equal(3, cache.GetAll().Count);
    }

    [Fact]
    public async Task Concurrent_updates_keep_the_cache_consistent()
    {
        var cache = S.Cache();
        for (var i = 0; i < 8; i++)
        {
            cache.Register(S.Desc("d" + i, DeviceClass.CardReader));
        }

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            for (var n = 0; n < 200; n++)
            {
                cache.ApplyStatus("d" + i, S.Card(n % 2 == 0 ? DeviceState.Online : DeviceState.Offline, S.T0.AddMilliseconds(n)));
            }
        })));

        Assert.All(cache.GetAll(), e => Assert.Equal(DeviceState.Offline, e.Status!.State));
        Assert.All(cache.GetAll(), e => Assert.Equal(200 + 1, e.Version));
    }

    private sealed class Thrower : IObserver<DeviceStateChange>
    {
        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(DeviceStateChange value) => throw new InvalidOperationException("subscriber bug");
    }
}
