using Atm360.EventProcessing;
using Atm360.Monitoring;

namespace ATM.EventProcessing.Tests;

public class QueueTests
{
    [Fact]
    public void Critical_events_are_served_before_routine_ones()
    {
        using var h = new Harness();
        h.Queue.Submit(h.Ev(sev: SeverityLevel.Info, type: "a", cls: EventClass.User));
        h.Queue.Submit(h.Ev(sev: SeverityLevel.Critical, type: "b"));
        h.Queue.Submit(h.Ev(sev: SeverityLevel.Warning, type: "c"));
        Assert.True(h.Queue.TryDequeue(out var first));
        Assert.Equal("b", first.EventType);
        Assert.True(h.Queue.TryDequeue(out var second));
        Assert.Equal("a", second.EventType);
    }

    [Fact]
    public void A_flood_of_routine_events_cannot_displace_a_fault()
    {
        using var h = new Harness(o => o.NormalQueueCapacity = 10);
        h.Queue.Submit(h.Ev(sev: SeverityLevel.Critical, type: "fault"));
        for (var i = 0; i < 1000; i++)
        {
            h.Queue.Submit(h.Ev(sev: SeverityLevel.Info, type: "n" + i, cls: EventClass.User));
        }

        Assert.Equal(11, h.Queue.Depth);
        Assert.True(h.Queue.TryDequeue(out var e));
        Assert.Equal("fault", e.EventType);
        var (n, c) = h.Queue.TotalDropped;
        Assert.Equal(990, n);
        Assert.Equal(0, c);
    }

    [Fact]
    public void Drops_are_counted_per_priority_and_reported_once()
    {
        using var h = new Harness(o => { o.NormalQueueCapacity = 1; o.CriticalQueueCapacity = 1; });
        h.Queue.Submit(h.Ev(sev: SeverityLevel.Info));
        h.Queue.Submit(h.Ev(sev: SeverityLevel.Info));
        h.Queue.Submit(h.Ev(sev: SeverityLevel.Major));
        h.Queue.Submit(h.Ev(sev: SeverityLevel.Major));
        h.Queue.Submit(h.Ev(sev: SeverityLevel.Major));
        Assert.Equal((1L, 2L), h.Queue.TakeDropped());
        Assert.Equal((0L, 0L), h.Queue.TakeDropped());
    }

    [Fact]
    public async Task Wait_returns_when_an_event_arrives_and_times_out_when_idle()
    {
        using var h = new Harness();
        Assert.False(await h.Queue.WaitAsync(TimeSpan.FromMilliseconds(30), CancellationToken.None));
        h.Queue.Submit(h.Ev());
        Assert.True(await h.Queue.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None));
    }

    [Fact]
    public void Submit_after_dispose_is_refused()
    {
        using var h = new Harness();
        h.Queue.Dispose();
        Assert.False(h.Queue.Submit(h.Ev()));
    }
}

public class DedupTests
{
    [Fact]
    public void First_event_is_forwarded_and_repeats_inside_the_window_are_suppressed()
    {
        using var h = new Harness();
        var sums = new List<AtmEvent>();
        Assert.True(h.Dedup.Admit(h.Ev(sec: 0, raw: 5), sums));
        Assert.False(h.Dedup.Admit(h.Ev(sec: 0.5, raw: 5), sums));
        Assert.False(h.Dedup.Admit(h.Ev(sec: 1.2, raw: 5), sums));
        Assert.Empty(sums);
    }

    [Fact]
    public void A_summary_with_the_count_is_emitted_when_the_burst_ends()
    {
        using var h = new Harness();
        var sums = new List<AtmEvent>();
        h.Dedup.Admit(h.Ev(sec: 0, raw: 5), sums);
        for (var i = 1; i <= 4; i++)
        {
            h.Dedup.Admit(h.Ev(sec: i * 0.1, raw: 5), sums);
        }

        Assert.True(h.Dedup.Admit(h.Ev(sec: 10, raw: 5), sums));
        var s = Assert.Single(sums);
        Assert.Equal(EventTypes.EventsSuppressed, s.EventType);
        Assert.Equal("4", s.Attribute("suppressed_count"));
        Assert.Equal(EventTypes.HardwareError, s.Attribute("original_type"));
        Assert.Equal(SeverityLevel.Info, s.Severity);
    }

    [Fact]
    public void Tick_flushes_a_finished_burst_without_a_following_event()
    {
        using var h = new Harness();
        var sums = new List<AtmEvent>();
        h.Dedup.Admit(h.Ev(sec: 0), sums);
        h.Dedup.Admit(h.Ev(sec: 0.1), sums);
        h.Dedup.Tick(Harness.T0.AddSeconds(0.5), sums);
        Assert.Empty(sums);
        h.Dedup.Tick(Harness.T0.AddSeconds(5), sums);
        Assert.Single(sums);
        h.Dedup.Tick(Harness.T0.AddSeconds(6), sums);
        Assert.Single(sums);
    }

    [Fact]
    public void A_storm_raises_the_summary_to_warning()
    {
        using var h = new Harness(o => o.StormThreshold = 5);
        var sums = new List<AtmEvent>();
        for (var i = 0; i <= 10; i++)
        {
            h.Dedup.Admit(h.Ev(sec: i * 0.05), sums);
        }

        h.Dedup.Tick(Harness.T0.AddSeconds(30), sums);
        Assert.Equal(SeverityLevel.Warning, Assert.Single(sums).Severity);
    }

    [Fact]
    public void Different_devices_raw_ids_or_severities_are_not_duplicates()
    {
        using var h = new Harness();
        var sums = new List<AtmEvent>();
        Assert.True(h.Dedup.Admit(h.Ev(device: "CDM1", raw: 1), sums));
        Assert.True(h.Dedup.Admit(h.Ev(device: "IDC1", raw: 1), sums));
        Assert.True(h.Dedup.Admit(h.Ev(device: "CDM1", raw: 2), sums));
        Assert.True(h.Dedup.Admit(h.Ev(device: "CDM1", raw: 1, sev: SeverityLevel.Critical), sums));
        Assert.True(h.Dedup.Admit(h.Ev(device: "CDM1", raw: 1, atm: "ATM2"), sums));
    }

    [Fact]
    public void Capacity_is_bounded_and_eviction_does_not_lose_a_pending_count()
    {
        using var h = new Harness(o => o.DedupCapacity = 3);
        var sums = new List<AtmEvent>();
        h.Dedup.Admit(h.Ev(device: "D0", sec: 0), sums);
        h.Dedup.Admit(h.Ev(device: "D0", sec: 0.1), sums);
        for (var i = 1; i <= 5; i++)
        {
            h.Dedup.Admit(h.Ev(device: "D" + i, sec: 0.2), sums);
        }

        Assert.True(h.Dedup.TrackedKeys <= 3);
        Assert.Contains(sums, s => s.DeviceId == "D0" && s.Attribute("suppressed_count") == "1");
    }

    [Fact]
    public void Pipeline_forwards_summary_then_event_and_counts_the_suppressed()
    {
        using var h = new Harness();
        h.Pipeline.Process(h.Ev(sec: 0, raw: 1));
        h.Pipeline.Process(h.Ev(sec: 0.1, raw: 1));
        h.Pipeline.Process(h.Ev(sec: 0.2, raw: 1));
        h.Pipeline.Process(h.Ev(sec: 20, raw: 1));
        Assert.Equal([EventTypes.HardwareError, EventTypes.EventsSuppressed, EventTypes.HardwareError], h.Published.Select(e => e.EventType));
        Assert.Equal(2, h.Metrics.Snapshot().Deduplicated);
    }

    [Fact]
    public void Agent_events_are_not_deduplicated()
    {
        using var h = new Harness();
        for (var i = 0; i < 3; i++)
        {
            h.Pipeline.Process(h.Ev(type: EventTypes.ConditionRaised, cls: EventClass.Agent, sev: SeverityLevel.Warning, sec: i * 0.1));
        }

        Assert.Equal(3, h.Published.Count(e => e.EventType == EventTypes.ConditionRaised));
    }
}

public class FilterTests
{
    [Fact]
    public void Default_rule_drops_routine_user_events_but_keeps_other_info_events()
    {
        using var h = new Harness();
        Assert.False(h.Filter.Passes(h.Ev(cls: EventClass.User, sev: SeverityLevel.Info, type: EventTypes.UserEvent)));
        Assert.True(h.Filter.Passes(h.Ev(cls: EventClass.User, sev: SeverityLevel.Warning, type: EventTypes.UserEvent)));
        Assert.True(h.Filter.Passes(h.Ev(cls: EventClass.System, sev: SeverityLevel.Info, type: EventTypes.DeviceStatusChanged)));
        Assert.Equal(1, h.Filter.ExcludedByRule["drop-info-user-events"]);
    }

    [Fact]
    public void First_matching_rule_wins()
    {
        using var h = new Harness(o =>
        {
            o.FilterRules.Clear();
            o.FilterRules.Add(new FilterRule { Name = "keep-atm1", Action = FilterAction.Include, AtmId = "ATM1" });
            o.FilterRules.Add(new FilterRule { Name = "drop-info", Action = FilterAction.Exclude, MaxSeverity = SeverityLevel.Info });
        });
        Assert.True(h.Filter.Passes(h.Ev(sev: SeverityLevel.Info, atm: "ATM1")));
        Assert.False(h.Filter.Passes(h.Ev(sev: SeverityLevel.Info, atm: "ATM2")));
    }

    [Fact]
    public void A_rule_cannot_hide_a_major_fault_unless_explicitly_allowed()
    {
        using var h = new Harness(o =>
        {
            o.FilterRules.Clear();
            o.FilterRules.Add(new FilterRule { Name = "oops", Action = FilterAction.Exclude, DeviceClass = Atm360.Devices.DeviceClass.CashDispenser });
        });
        Assert.True(h.Filter.Passes(h.Ev(sev: SeverityLevel.Major)));
        Assert.True(h.Filter.Passes(h.Ev(sev: SeverityLevel.Critical)));
        Assert.False(h.Filter.Passes(h.Ev(sev: SeverityLevel.Minor)));
        Assert.Equal(2, h.Metrics.Snapshot().FilterGuardOverrides);

        using var allowed = new Harness(o =>
        {
            o.AllowExcludingHighSeverity = true;
            o.FilterRules.Clear();
            o.FilterRules.Add(new FilterRule { Name = "x", Action = FilterAction.Exclude });
        });
        Assert.False(allowed.Filter.Passes(allowed.Ev(sev: SeverityLevel.Critical)));
    }

    [Fact]
    public void Default_action_exclude_works_for_an_allow_list_setup()
    {
        using var h = new Harness(o =>
        {
            o.FilterRules.Clear();
            o.DefaultFilterAction = FilterAction.Exclude;
            o.FilterRules.Add(new FilterRule { Name = "only-system", Action = FilterAction.Include, EventClass = EventClass.System });
        });
        Assert.True(h.Filter.Passes(h.Ev(cls: EventClass.System)));
        Assert.False(h.Filter.Passes(h.Ev(cls: EventClass.Service, sev: SeverityLevel.Info)));
    }
}

public class CorrelationTests
{
    [Fact]
    public void Events_on_one_device_inside_the_gap_share_an_episode_key_and_a_late_one_starts_a_new_episode()
    {
        using var h = new Harness();
        var d = new List<AtmEvent>();
        var a = h.Correlation.Correlate(h.Ev(sec: 0, sev: SeverityLevel.Major), d);
        var b = h.Correlation.Correlate(h.Ev(sec: 10, sev: SeverityLevel.Info, type: EventTypes.DeviceStatusChanged), d);
        var c = h.Correlation.Correlate(h.Ev(sec: 100, sev: SeverityLevel.Major), d);
        Assert.NotNull(a.CorrelationKey);
        Assert.Equal(a.CorrelationKey, b.CorrelationKey);
        Assert.NotEqual(a.CorrelationKey, c.CorrelationKey);
        Assert.True(a.CorrelationKey!.Length <= 64);
    }

    [Fact]
    public void Routine_events_do_not_open_an_episode()
    {
        using var h = new Harness();
        var e = h.Correlation.Correlate(h.Ev(sev: SeverityLevel.Info, type: EventTypes.DeviceStatusChanged), []);
        Assert.Null(e.CorrelationKey);
    }

    [Fact]
    public void A_second_device_failing_soon_after_is_grouped_under_the_root_and_one_cascade_event_is_derived()
    {
        using var h = new Harness();
        var d = new List<AtmEvent>();
        var root = h.Correlation.Correlate(h.Ev(device: "CDM1", sec: 0, sev: SeverityLevel.Major), d);
        var follow = h.Correlation.Correlate(h.Ev(device: "IDC1", sec: 3, sev: SeverityLevel.Major), d);
        var third = h.Correlation.Correlate(h.Ev(device: "PTR1", sec: 4, sev: SeverityLevel.Critical), d);
        Assert.Equal(root.CorrelationKey, follow.CorrelationKey);
        Assert.Equal(root.CorrelationKey, third.CorrelationKey);
        Assert.Equal(root.EventId, follow.RootEventId);
        Assert.NotNull(follow.Attribute("episode"));
        var cascade = Assert.Single(d, x => x.EventType == EventTypes.CascadeDetected);
        Assert.Equal("CDM1", cascade.Attribute("root_device"));
        Assert.Equal("CDM1", cascade.DeviceId);
        Assert.Equal(root.EventId, cascade.RootEventId);
    }

    [Fact]
    public void Failures_outside_the_window_or_on_different_atms_are_not_a_cascade()
    {
        using var h = new Harness();
        var d = new List<AtmEvent>();
        h.Correlation.Correlate(h.Ev(device: "CDM1", sec: 0), d);
        var late = h.Correlation.Correlate(h.Ev(device: "IDC1", sec: 60), d);
        var other = h.Correlation.Correlate(h.Ev(device: "IDC1", sec: 61, atm: "ATM2"), d);
        Assert.Null(late.RootEventId);
        Assert.Null(other.RootEventId);
        Assert.Empty(d);
    }

    [Fact]
    public void Minor_events_do_not_trigger_cascades()
    {
        using var h = new Harness();
        var d = new List<AtmEvent>();
        h.Correlation.Correlate(h.Ev(device: "CDM1", sec: 0, sev: SeverityLevel.Major), d);
        var e = h.Correlation.Correlate(h.Ev(device: "IDC1", sec: 1, sev: SeverityLevel.Minor), d);
        Assert.Null(e.RootEventId);
        Assert.Empty(d);
    }

    [Fact]
    public void Three_of_the_same_fault_within_the_hour_raise_one_recurrence_event_per_cooldown()
    {
        using var h = new Harness();
        var d = new List<AtmEvent>();
        for (var i = 0; i < 6; i++)
        {
            h.Correlation.Correlate(h.Ev(sec: i * 300, sev: SeverityLevel.Minor), d);
        }

        var r = Assert.Single(d);
        Assert.Equal(EventTypes.RecurringFault, r.EventType);
        Assert.Equal("3", r.Attribute("count"));
        Assert.Equal(EventTypes.HardwareError, r.Attribute("original_type"));
        h.Correlation.Correlate(h.Ev(sec: 3 * 3600, sev: SeverityLevel.Minor), d);
        h.Correlation.Correlate(h.Ev(sec: 3 * 3600 + 1, sev: SeverityLevel.Minor), d);
        h.Correlation.Correlate(h.Ev(sec: 3 * 3600 + 2, sev: SeverityLevel.Minor), d);
        Assert.Equal(2, d.Count);
    }

    [Fact]
    public void Events_far_apart_do_not_count_as_recurring()
    {
        using var h = new Harness();
        var d = new List<AtmEvent>();
        for (var i = 0; i < 5; i++)
        {
            h.Correlation.Correlate(h.Ev(sec: i * 7200, sev: SeverityLevel.Major), d);
        }

        Assert.Empty(d);
    }

    [Fact]
    public void Pipeline_events_about_events_are_not_correlated_again()
    {
        using var h = new Harness();
        var d = new List<AtmEvent>();
        var s = h.Factory.Create("ATM1", EventClass.Agent, EventTypes.EventsSuppressed, SeverityLevel.Major, Harness.T0, "CDM1");
        for (var i = 0; i < 5; i++)
        {
            Assert.Null(h.Correlation.Correlate(s, d).CorrelationKey);
        }

        Assert.Empty(d);
    }

    [Fact]
    public void Expire_releases_state()
    {
        using var h = new Harness();
        var d = new List<AtmEvent>();
        var a = h.Correlation.Correlate(h.Ev(sec: 0), d);
        h.Correlation.Expire(Harness.T0.AddHours(5));
        var b = h.Correlation.Correlate(h.Ev(sec: 5 * 3600, sev: SeverityLevel.Info, type: EventTypes.DeviceStatusChanged), d);
        Assert.NotNull(a.CorrelationKey);
        Assert.Null(b.CorrelationKey);
    }
}
