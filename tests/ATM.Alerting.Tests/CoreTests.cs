using Atm360.Alerting;

namespace Atm360.Alerting.Tests;

internal static class F
{
    public static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    public static RuleDef Rule(Func<RuleDef, RuleDef>? with = null)
    {
        var r = new RuleDef { RuleId = 7, Name = "Cash low", EventType = "ConditionRaised", Condition = "CashLow", AlertType = "CashLow", Title = "Cash is running low", ClearEventType = "ConditionCleared" };
        return with is null ? r : with(r);
    }

    public static EventFacts Event(Func<EventFacts, EventFacts>? with = null)
    {
        var e = new EventFacts { EventId = Guid.NewGuid(), AtmId = 1, DeviceId = 10, DeviceClass = 2, VendorType = 1, EventType = "ConditionRaised", Condition = "CashLow", Severity = Sev.Major, OccurredUtc = Now.AddSeconds(-5), ReceivedUtc = Now };
        return with is null ? e : with(e);
    }

    public static AtmFacts Atm(byte crit = 0, DateTime? ms = null, DateTime? me = null) => new(1, "ATM1", "Dubai", crit, ms, me);

    public static ActiveAlert Active(byte state = AlertStates.Open, byte sev = Sev.Major, DateTime? last = null, DateTime? clear = null) => new(100, state, sev, last ?? Now.AddMinutes(-1), clear, null);
}

public class RuleMatcherTests
{
    [Fact]
    public void An_event_matches_on_type_condition_and_minimum_severity()
    {
        var r = F.Rule();
        Assert.True(RuleMatcher.Raises(r, F.Event()));
        Assert.False(RuleMatcher.Raises(r, F.Event(e => e with { EventType = "HardwareError" })));
        Assert.False(RuleMatcher.Raises(r, F.Event(e => e with { Condition = "PaperLow" })));
        Assert.False(RuleMatcher.Raises(r, F.Event(e => e with { Condition = null })));
        Assert.True(RuleMatcher.Raises(r, F.Event(e => e with { Condition = "cashlow" })));   // condition names are matched without regard to case
        Assert.False(RuleMatcher.Raises(F.Rule(x => x with { MinEventSeverity = Sev.Critical }), F.Event()));
        Assert.False(RuleMatcher.Raises(F.Rule(x => x with { Enabled = false }), F.Event()));
    }

    [Fact]
    public void A_rule_without_a_condition_matches_every_condition_and_device_and_vendor_filters_apply()
    {
        Assert.True(RuleMatcher.Raises(F.Rule(x => x with { Condition = null }), F.Event(e => e with { Condition = "Anything" })));
        Assert.False(RuleMatcher.Raises(F.Rule(x => x with { DeviceClass = 5 }), F.Event()));
        Assert.True(RuleMatcher.Raises(F.Rule(x => x with { DeviceClass = 2 }), F.Event()));
        Assert.False(RuleMatcher.Raises(F.Rule(x => x with { VendorType = 3 }), F.Event()));
        Assert.True(RuleMatcher.Raises(F.Rule(x => x with { VendorType = 1 }), F.Event()));
    }

    [Fact]
    public void A_clear_event_needs_the_same_condition_and_a_configured_clear_type()
    {
        var clear = F.Event(e => e with { EventType = "ConditionCleared", Severity = Sev.Info });
        Assert.True(RuleMatcher.Clears(F.Rule(), clear));
        Assert.False(RuleMatcher.Clears(F.Rule(), clear with { Condition = "PaperLow" }));
        Assert.False(RuleMatcher.Clears(F.Rule(x => x with { ClearEventType = null }), clear));
        Assert.False(RuleMatcher.Clears(F.Rule(x => x with { Enabled = false }), clear));
        Assert.False(RuleMatcher.Raises(F.Rule(), clear));
    }

    [Fact]
    public void The_dedup_key_is_per_device_or_per_atm_by_scope_and_separates_rules_and_atms()
    {
        var device = F.Rule();
        var atm = F.Rule(x => x with { Scope = RuleScope.Atm });
        Assert.Equal("A1:R7:D10", RuleMatcher.DedupKey(device, 1, 10));
        Assert.Equal("A1:R7:D0", RuleMatcher.DedupKey(device, 1, null));
        Assert.Equal("A1:R7", RuleMatcher.DedupKey(atm, 1, 10));
        Assert.NotEqual(RuleMatcher.DedupKey(device, 1, 10), RuleMatcher.DedupKey(device, 2, 10));
        Assert.NotEqual(RuleMatcher.DedupKey(device, 1, 10), RuleMatcher.DedupKey(device with { RuleId = 8 }, 1, 10));
        Assert.True(RuleMatcher.DedupKey(device with { RuleId = int.MaxValue }, int.MaxValue, int.MaxValue).Length <= 64);   // fits CorrelationKey
    }
}

public class SeverityMatrixTests
{
    [Theory]
    [InlineData(Sev.Warning, 0, Sev.Warning)]
    [InlineData(Sev.Warning, 1, Sev.Minor)]
    [InlineData(Sev.Warning, 2, Sev.Major)]
    [InlineData(Sev.Major, 2, Sev.Critical)]
    [InlineData(Sev.Critical, 2, Sev.Critical)]
    [InlineData(Sev.Info, 9, Sev.Minor)]
    public void Critical_sites_lift_severity_and_it_is_capped(byte eventSeverity, byte criticality, byte expected) =>
        Assert.Equal(expected, SeverityMatrix.Effective(F.Rule(), eventSeverity, criticality));

    [Fact]
    public void A_base_severity_replaces_the_events_and_uplift_can_be_switched_off()
    {
        Assert.Equal(Sev.Critical, SeverityMatrix.Effective(F.Rule(x => x with { BaseSeverity = Sev.Critical }), Sev.Info, 0));
        Assert.Equal(Sev.Major, SeverityMatrix.Effective(F.Rule(x => x with { BaseSeverity = Sev.Major, CriticalityUplift = false }), Sev.Info, 2));
    }
}

public class AlertDeciderTests
{
    private static RaiseDecision Raise(RuleDef? rule = null, EventFacts? ev = null, AtmFacts? atm = null, ActiveAlert? active = null, RecentResolved? recent = null, long? parent = null, DateTime? now = null) =>
        AlertDecider.OnRaise(rule ?? F.Rule(), ev ?? F.Event(), atm ?? F.Atm(), active, recent, parent, now ?? F.Now);

    [Fact]
    public void A_first_event_raises_a_new_alert_and_notifies()
    {
        var d = Raise();
        Assert.Equal((RaiseOutcome.New, Sev.Major, false, true), (d.Outcome, d.Severity, d.Suppress, d.Notify));
    }

    [Fact]
    public void A_repeat_adds_an_occurrence_keeps_the_higher_severity_and_stays_quiet()
    {
        var d = Raise(active: F.Active(sev: Sev.Critical));
        Assert.Equal((RaiseOutcome.AddOccurrence, Sev.Critical, false), (d.Outcome, d.Severity, d.Notify));
        Assert.Equal(Sev.Critical, Raise(ev: F.Event(e => e with { Severity = Sev.Critical }), active: F.Active(sev: Sev.Minor)).Severity);
    }

    [Fact]
    public void A_maintenance_window_suppresses_the_new_alert_without_notifying()
    {
        var atm = F.Atm(ms: F.Now.AddHours(-1), me: F.Now.AddHours(1));
        var d = Raise(atm: atm);
        Assert.Equal((true, "Maintenance", false), (d.Suppress, d.SuppressReason, d.Notify));
        Assert.False(Raise(atm: F.Atm(ms: F.Now.AddHours(1), me: F.Now.AddHours(2))).Suppress);   // window in the future
        Assert.False(Raise(atm: F.Atm(ms: F.Now.AddHours(-2), me: F.Now.AddHours(-1))).Suppress);   // window already over
    }

    [Fact]
    public void An_active_parent_suppresses_children_but_not_other_parents()
    {
        var d = Raise(parent: 55);
        Assert.Equal((true, "Parent", 55L, false), (d.Suppress, d.SuppressReason, d.ParentAlertId, d.Notify));
        Assert.False(Raise(rule: F.Rule(x => x with { SuppressesChildren = true }), parent: 55).Suppress);
    }

    [Fact]
    public void Maintenance_takes_precedence_over_a_parent_as_the_stated_reason()
    {
        var d = Raise(atm: F.Atm(ms: F.Now.AddHours(-1), me: F.Now.AddHours(1)), parent: 55);
        Assert.Equal("Maintenance", d.SuppressReason);
        Assert.Null(d.ParentAlertId);
    }

    [Fact]
    public void An_event_that_is_old_when_seen_is_recorded_but_not_announced()
    {
        var d = Raise(ev: F.Event(e => e with { OccurredUtc = F.Now.AddHours(-3), Replayed = true }));
        Assert.Equal((RaiseOutcome.New, false), (d.Outcome, d.Notify));
        Assert.Contains("not announced", d.Note);
        Assert.True(Raise(ev: F.Event(e => e with { OccurredUtc = F.Now.AddMinutes(-14) })).Notify);   // inside the 15 minute allowance
    }

    [Fact]
    public void A_rule_can_opt_out_of_notifications()
    {
        Assert.False(Raise(rule: F.Rule(x => x with { NotifyOnRaise = false })).Notify);
    }

    [Fact]
    public void A_recently_resolved_alert_is_reopened_not_duplicated_and_the_first_reopens_notify()
    {
        var recent = new RecentResolved(90, F.Now.AddMinutes(-5), 0, null);
        var d = Raise(recent: recent);
        Assert.Equal((RaiseOutcome.Reopen, 1, true), (d.Outcome, d.ReopenCount, d.Notify));
        Assert.Equal(recent.ResolvedUtc, d.FlapWindowStartUtc);
    }

    [Fact]
    public void Reopening_at_the_threshold_inside_the_window_holds_notifications_and_says_so()
    {
        var start = F.Now.AddMinutes(-20);
        var d = Raise(recent: new RecentResolved(90, F.Now.AddMinutes(-2), 2, start));   // third reopen, default threshold 3
        Assert.Equal((RaiseOutcome.Reopen, 3, false), (d.Outcome, d.ReopenCount, d.Notify));
        Assert.Contains("Flapping", d.Note);
        Assert.Equal(start, d.FlapWindowStartUtc);
    }

    [Fact]
    public void An_old_flap_window_starts_counting_again()
    {
        var d = Raise(recent: new RecentResolved(90, F.Now.AddMinutes(-2), 5, F.Now.AddHours(-2)));
        Assert.Equal((1, true), (d.ReopenCount, d.Notify));
    }

    [Fact]
    public void Resolved_long_ago_means_a_fresh_alert_and_a_zero_window_turns_flap_handling_off()
    {
        Assert.Equal(RaiseOutcome.New, Raise(recent: new RecentResolved(90, F.Now.AddHours(-3), 0, null)).Outcome);
        Assert.Equal(RaiseOutcome.New, Raise(rule: F.Rule(x => x with { FlapWindowMinutes = 0 }), recent: new RecentResolved(90, F.Now.AddSeconds(-30), 0, null)).Outcome);
    }

    [Fact]
    public void A_clear_is_recorded_only_if_it_is_not_older_than_the_last_occurrence()
    {
        var ev = F.Event(e => e with { OccurredUtc = F.Now });
        Assert.True(AlertDecider.ShouldRecordClear(F.Active(last: F.Now.AddMinutes(-1)), ev));
        Assert.False(AlertDecider.ShouldRecordClear(F.Active(last: F.Now.AddMinutes(1)), ev));          // a later occurrence already happened
        Assert.False(AlertDecider.ShouldRecordClear(F.Active(clear: F.Now.AddSeconds(5)), ev));        // already cleared later
        Assert.False(AlertDecider.ShouldRecordClear(null, ev));
    }

    [Fact]
    public void An_alert_resolves_after_the_hold_following_a_clear_or_after_quiet_time()
    {
        var rule = F.Rule(x => x with { ResolveHoldSeconds = 60, QuietResolveMinutes = 120 });
        Assert.Null(AlertDecider.ResolveDue(rule, F.Active(), F.Now));
        Assert.Null(AlertDecider.ResolveDue(rule, F.Active(clear: F.Now.AddSeconds(-59)), F.Now));
        Assert.Contains("Cleared", AlertDecider.ResolveDue(rule, F.Active(clear: F.Now.AddSeconds(-60)), F.Now));
        Assert.Contains("No recurrence", AlertDecider.ResolveDue(rule, F.Active(last: F.Now.AddMinutes(-121)), F.Now));
        Assert.Null(AlertDecider.ResolveDue(F.Rule(), F.Active(last: F.Now.AddDays(-30)), F.Now));   // no quiet rule: only a clear resolves it
    }
}

public class EscalationAndRoutingTests
{
    private static readonly EscalationStep[] Steps =
    [
        new(1, Sev.Major, 1, 15, 100), new(2, Sev.Major, 1, 20, 101), new(3, Sev.Major, 2, 30, 102), new(4, Sev.Critical, 3, 10, 103),
    ];

    private static ChannelDef Ch(int id, byte min = Sev.Major, string? region = null, bool raise = true, bool resolve = true, bool enabled = true) =>
        new(id, $"c{id}", "Email", "a@b.c", null, min, region, raise, resolve, enabled);

    [Fact]
    public void The_next_level_is_due_after_the_shortest_step_and_only_for_severities_it_applies_to()
    {
        Assert.Equal(F.Now.AddMinutes(15), EscalationPlanner.DueAt(Steps, Sev.Major, 1, F.Now));
        Assert.Equal(F.Now.AddMinutes(30), EscalationPlanner.DueAt(Steps, Sev.Major, 2, F.Now));
        Assert.Null(EscalationPlanner.DueAt(Steps, Sev.Major, 3, F.Now));        // level 3 is for Critical only
        Assert.Equal(F.Now.AddMinutes(10), EscalationPlanner.DueAt(Steps, Sev.Critical, 3, F.Now));
        Assert.Null(EscalationPlanner.DueAt(Steps, Sev.Warning, 1, F.Now));
        Assert.Equal([100, 101], EscalationPlanner.StepsFor(Steps, Sev.Major, 1).Select(s => s.ChannelId).Order().ToArray());
    }

    [Fact]
    public void Raise_notifications_respect_severity_region_flags_and_enabled()
    {
        var all = new[] { Ch(1), Ch(2, min: Sev.Critical), Ch(3, region: "Abu Dhabi"), Ch(4, region: "dubai"), Ch(5, raise: false), Ch(6, enabled: false) };
        Assert.Equal([1, 4], NotificationRouter.ForState(all, NotificationKinds.Raised, Sev.Major, "Dubai").Select(c => c.ChannelId).Order().ToArray());
        Assert.Equal([1, 2, 4], NotificationRouter.ForState(all, NotificationKinds.Raised, Sev.Critical, "Dubai").Select(c => c.ChannelId).Order().ToArray());
        Assert.Equal([1, 4, 5], NotificationRouter.ForState(all, NotificationKinds.Resolved, Sev.Major, "Dubai").Select(c => c.ChannelId).Order().ToArray());
        Assert.Empty(NotificationRouter.ForState(all, NotificationKinds.Raised, Sev.Warning, "Dubai"));
    }

    [Fact]
    public void Escalation_reaches_the_channels_of_the_step_even_below_their_normal_minimum_but_not_other_regions()
    {
        var all = new[] { Ch(100, min: Sev.Critical), Ch(101, region: "Sharjah"), Ch(102) };
        var steps = EscalationPlanner.StepsFor(Steps, Sev.Major, 1);
        Assert.Equal([100], NotificationRouter.ForEscalation(all, steps, Sev.Major, "Dubai").Select(c => c.ChannelId).ToArray());
    }

    [Fact]
    public void The_dedup_key_is_stable_for_the_same_transition_and_differs_otherwise()
    {
        var k = NotificationRouter.DedupKey(5, "Raised", 0, 3, F.Now);
        Assert.Equal(k, NotificationRouter.DedupKey(5, "Raised", 0, 3, F.Now.AddMilliseconds(400)));
        Assert.NotEqual(k, NotificationRouter.DedupKey(5, "Raised", 0, 3, F.Now.AddSeconds(1)));
        Assert.NotEqual(k, NotificationRouter.DedupKey(5, "Escalated", 1, 3, F.Now));
        Assert.True(k.Length <= 80);
    }
}

public class RetryAndPayloadTests
{
    [Fact]
    public void Delay_doubles_with_jitter_is_capped_and_never_below_a_second()
    {
        var p = new RetryPolicy(8, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10));
        Assert.Equal(30, p.Delay(1, 1.0).TotalSeconds);
        Assert.Equal(60, p.Delay(2, 1.0).TotalSeconds);
        Assert.Equal(15, p.Delay(1, 0.0).TotalSeconds);
        Assert.Equal(600, p.Delay(12, 1.0).TotalSeconds);
        Assert.Equal(600, p.Delay(500, 1.0).TotalSeconds);
        Assert.True(new RetryPolicy(8, TimeSpan.FromMilliseconds(1), TimeSpan.FromMinutes(1)).Delay(1, 0).TotalSeconds >= 1);
    }

    [Fact]
    public void Giving_up_happens_at_the_attempt_limit_or_immediately_for_permanent_failures()
    {
        var p = new RetryPolicy(3);
        Assert.False(p.GiveUp(2, false));
        Assert.True(p.GiveUp(3, false));
        Assert.True(p.GiveUp(1, true));
        Assert.Equal(TimeSpan.FromSeconds(30), p.InitialDelay);
        Assert.Equal(TimeSpan.FromMinutes(30), p.MaxDelay);
    }

    [Theory]
    [InlineData(400, true)]
    [InlineData(401, true)]
    [InlineData(404, true)]
    [InlineData(408, false)]
    [InlineData(429, false)]
    [InlineData(500, false)]
    [InlineData(503, false)]
    [InlineData(200, false)]
    public void Only_final_client_errors_are_permanent(int status, bool permanent) => Assert.Equal(permanent, RetryPolicy.IsPermanent(status));

    private static NotificationPayload Payload(string kind = "Raised", byte level = 0) =>
        new(kind, level, Guid.Parse("11111111-2222-3333-4444-555555555555"), "ATM1", "Dubai", "CashLow", "Cash is running low", "Major", "Open", 3, F.Now.AddHours(-1), F.Now, "detail");

    [Fact]
    public void A_payload_round_trips_and_carries_no_unexpected_fields()
    {
        var json = PayloadCodec.Serialize(Payload());
        Assert.Equal(Payload(), PayloadCodec.Deserialize(json));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(["kind", "level", "alertUid", "terminalId", "region", "alertType", "title", "severity", "state", "occurrenceCount", "firstSeenUtc", "lastSeenUtc", "note"],
            doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray());
    }

    [Fact]
    public void Subjects_and_bodies_say_what_happened()
    {
        Assert.Equal("[ATM360] Major: Cash is running low - ATM1", PayloadCodec.Subject(Payload()));
        Assert.Contains("ESCALATED (level 2)", PayloadCodec.Subject(Payload("Escalated", 2)));
        Assert.Contains("Resolved:", PayloadCodec.Subject(Payload("Resolved")));
        Assert.Contains("Active again", PayloadCodec.Subject(Payload("Released")));
        var body = PayloadCodec.Body(Payload());
        Assert.Contains("ATM1 (Dubai)", body);
        Assert.Contains("Occurrences: 3", body);
        Assert.Contains("11111111-2222-3333-4444-555555555555", body);
    }
}
