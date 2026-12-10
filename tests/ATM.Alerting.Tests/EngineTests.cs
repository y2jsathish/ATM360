using System.Text.Json;
using Atm360.Alerting;
using Atm360.Alerting.Engine;

namespace Atm360.Alerting.Tests;

[Collection("engine")]
public class EngineTests
{
    public EngineTests()
    {
        // channels, steps and queued notifications from other tests must not receive this test's alerts
        Db.CleanChannels();
    }

    private static string Cond() => Db.Unique("C");

    [SqlFact]
    public async Task A_condition_event_raises_an_alert_with_matrix_severity_history_state_and_a_moved_read_position()
    {
        var atm = Db.SeedAtm(criticality: 1);
        var cond = Cond();
        var rule = Db.Rule(cond, cond);
        var rig = new Rig();
        await rig.ReloadAsync();
        await rig.RaiseAsync(atm, atm.DeviceA, cond, severity: Sev.Warning);

        var a = Db.Only(atm, cond);
        Assert.Equal((AlertStates.Open, Sev.Minor, 1), (a.State, a.Severity, a.Occurrences));   // Warning lifted one level at a High site
        Assert.Equal($"A{atm.AtmId}:R{rule}:D{atm.DeviceA}", a.Key);
        Assert.Equal(atm.DeviceA, a.DeviceId);
        var h = Assert.Single(Db.History(a.AlertId));
        Assert.Equal((AlertActions.Raised, (byte)AlertStates.Open, "system:alert-engine"), (h.Action, h.To, h.Actor));
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM alr.AlertEngineState WHERE AlertId = @a AND RuleId = @r AND SuppressReason IS NULL", ("@a", a.AlertId), ("@r", rule)));
        Assert.Contains(a.AlertId, rig.Sink.Changed);
        Assert.True(Db.Scalar<DateTime>("SELECT ReceivedUtc FROM alr.EngineCheckpoint WHERE Name = @n", ("@n", Rig.CheckpointName)) > rig.Now.AddSeconds(-30));
    }

    [SqlFact]
    public async Task Repeats_count_on_one_alert_per_device_and_nothing_is_applied_twice()
    {
        var atm = Db.SeedAtm();
        var cond = Cond();
        Db.Rule(cond, cond);
        var rig = new Rig();
        await rig.ReloadAsync();
        await rig.RaiseAsync(atm, atm.DeviceA, cond, Sev.Minor);
        await rig.RaiseAsync(atm, atm.DeviceA, cond, Sev.Critical);
        await rig.RaiseAsync(atm, atm.DeviceB, cond, Sev.Minor);
        Assert.Equal(0, await rig.FeedAsync());   // reading again finds nothing new

        var both = Db.Alerts(atm, cond);
        Assert.Equal(2, both.Count);
        var a = both.Single(x => x.DeviceId == atm.DeviceA);
        Assert.Equal((2, Sev.Critical), (a.Occurrences, a.Severity));   // severity only rises while the alert lives
        Assert.Equal(1, both.Single(x => x.DeviceId == atm.DeviceB).Occurrences);
        Assert.Equal([AlertActions.Raised, AlertActions.OccurrenceAdded], Db.History(a.AlertId).Select(x => x.Action).ToArray());
    }

    [SqlFact]
    public async Task A_cleared_alert_resolves_after_the_hold_but_not_if_it_comes_back_first()
    {
        var atm = Db.SeedAtm();
        var cond = Cond();
        Db.Rule(cond, cond);
        var rig = new Rig();
        await rig.ReloadAsync();
        await rig.RaiseAsync(atm, atm.DeviceA, cond);
        await rig.ClearAsync(atm, atm.DeviceA, cond);
        rig.Advance(TimeSpan.FromSeconds(30));
        await rig.SweepAsync();
        Assert.Equal(AlertStates.Open, Db.Only(atm, cond).State);   // hold (60 s) not over

        await rig.RaiseAsync(atm, atm.DeviceA, cond);                // back before the hold ended
        rig.Advance(TimeSpan.FromSeconds(120));
        await rig.SweepAsync();
        var a = Db.Only(atm, cond);
        Assert.Equal((AlertStates.Open, 2), (a.State, a.Occurrences));

        await rig.ClearAsync(atm, atm.DeviceA, cond);
        rig.Advance(TimeSpan.FromSeconds(61));
        await rig.SweepAsync();
        a = Db.Only(atm, cond);
        Assert.Equal(AlertStates.Resolved, a.State);
        Assert.Contains("Cleared", a.Reason);
        Assert.Equal(AlertActions.AutoResolved, Db.History(a.AlertId)[^1].Action);
    }

    [SqlFact]
    public async Task A_clear_that_arrives_before_the_alert_exists_does_nothing_and_an_old_clear_cannot_cancel_a_newer_problem()
    {
        var atm = Db.SeedAtm();
        var cond = Cond();
        Db.Rule(cond, cond);
        var rig = new Rig();
        await rig.ReloadAsync();
        await rig.ClearAsync(atm, atm.DeviceA, cond);
        Assert.Empty(Db.Alerts(atm, cond));

        var earlier = rig.Now.AddSeconds(-20);
        await rig.RaiseAsync(atm, atm.DeviceA, cond);
        await rig.ClearAsync(atm, atm.DeviceA, cond, occurred: earlier);   // device says it cleared before the problem was last seen
        rig.Advance(TimeSpan.FromMinutes(5));
        await rig.SweepAsync();
        Assert.Equal(AlertStates.Open, Db.Only(atm, cond).State);
    }

    [SqlFact]
    public async Task Flapping_reopens_the_same_alert_and_stops_notifying_at_the_threshold()
    {
        var atm = Db.SeedAtm();
        var cond = Cond();
        Db.Rule(cond, cond);
        var ch = Db.Channel();
        var rig = new Rig();
        await rig.ReloadAsync();

        async Task<Db.AlertRow> Cycle()
        {
            await rig.ClearAsync(atm, atm.DeviceA, cond);
            rig.Advance(TimeSpan.FromSeconds(61));
            await rig.SweepAsync();
            Assert.Equal(AlertStates.Resolved, Db.Only(atm, cond).State);
            rig.Advance(TimeSpan.FromSeconds(30));
            await rig.RaiseAsync(atm, atm.DeviceA, cond);
            return Db.Only(atm, cond);
        }

        await rig.RaiseAsync(atm, atm.DeviceA, cond);
        var id = Db.Only(atm, cond).AlertId;
        Assert.Single(Db.Outbox(id), o => o.Kind == "Raised");

        var second = await Cycle();   // reopen 1: announced
        var third = await Cycle();    // reopen 2: announced
        var fourth = await Cycle();   // reopen 3: threshold reached, held
        Assert.All(new[] { second, third, fourth }, a => Assert.Equal((id, AlertStates.Open), (a.AlertId, a.State)));   // always the same alert
        Assert.Equal(3, Db.Outbox(id).Count(o => o.Kind == "Raised" && o.ChannelId == ch));
        Assert.Contains(Db.History(id), h => h.Action == AlertActions.Reopened && h.Notes!.Contains("Flapping"));
        Assert.Equal(3, Db.Scalar<int>("SELECT ReopenCount FROM alr.AlertEngineState WHERE AlertId = @a", ("@a", id)));
    }

    [SqlFact]
    public async Task A_parent_alert_holds_back_new_child_alerts_and_releases_them_when_it_ends()
    {
        var atm = Db.SeedAtm();
        var pc = Cond();
        var cc = Cond();
        Db.Rule(pc, pc, v => v["SuppressesChildren"] = true);
        Db.Rule(cc, cc);
        var ch = Db.Channel();
        var rig = new Rig();
        await rig.ReloadAsync();

        await rig.RaiseAsync(atm, atm.DeviceA, pc);
        await rig.RaiseAsync(atm, atm.DeviceB, cc);
        var parent = Db.Only(atm, pc);
        var child = Db.Only(atm, cc);
        Assert.Equal(AlertStates.Suppressed, child.State);
        Assert.Equal((parent.AlertId, "Parent"), (Db.Scalar<long>("SELECT ParentAlertId FROM alr.AlertEngineState WHERE AlertId = @a", ("@a", child.AlertId)), Db.Scalar<string>("SELECT SuppressReason FROM alr.AlertEngineState WHERE AlertId = @a", ("@a", child.AlertId))));
        Assert.Empty(Db.Outbox(child.AlertId));                       // a suppressed alert tells nobody
        Assert.Single(Db.Outbox(parent.AlertId));

        await rig.ClearAsync(atm, atm.DeviceA, pc);
        rig.Advance(TimeSpan.FromSeconds(61));
        await rig.SweepAsync();                                       // parent resolves, then the child is released in the same pass
        Assert.Equal(AlertStates.Resolved, Db.Only(atm, pc).State);
        child = Db.Only(atm, cc);
        Assert.Equal(AlertStates.Open, child.State);
        Assert.Equal(AlertActions.Unsuppressed, Db.History(child.AlertId)[^1].Action);
        var released = Assert.Single(Db.Outbox(child.AlertId));
        Assert.Equal(("Released", ch), (released.Kind, released.ChannelId));
    }

    [SqlFact]
    public async Task A_child_raised_before_its_parent_stays_open()
    {
        var atm = Db.SeedAtm();
        var pc = Cond();
        var cc = Cond();
        Db.Rule(pc, pc, v => v["SuppressesChildren"] = true);
        Db.Rule(cc, cc);
        var rig = new Rig();
        await rig.ReloadAsync();
        await rig.RaiseAsync(atm, atm.DeviceB, cc);
        await rig.RaiseAsync(atm, atm.DeviceA, pc);
        Assert.Equal(AlertStates.Open, Db.Only(atm, cc).State);
        Assert.Equal(AlertStates.Open, Db.Only(atm, pc).State);
    }

    [SqlFact]
    public async Task A_maintenance_window_holds_alerts_back_and_releases_them_if_the_problem_outlasts_it()
    {
        var rig = new Rig();
        var atm = Db.SeedAtm(maintenanceStart: rig.Now.AddHours(-1), maintenanceEnd: rig.Now.AddHours(1));
        var cond = Cond();
        Db.Rule(cond, cond);
        var ch = Db.Channel();
        await rig.ReloadAsync();
        await rig.RaiseAsync(atm, atm.DeviceA, cond);
        var a = Db.Only(atm, cond);
        Assert.Equal(AlertStates.Suppressed, a.State);
        Assert.Equal("Maintenance", Db.Scalar<string>("SELECT SuppressReason FROM alr.AlertEngineState WHERE AlertId = @a", ("@a", a.AlertId)));
        Assert.Empty(Db.Outbox(a.AlertId));

        rig.Advance(TimeSpan.FromMinutes(30));
        await rig.SweepAsync();
        Assert.Equal(AlertStates.Suppressed, Db.Only(atm, cond).State);   // still inside the window

        rig.Advance(TimeSpan.FromHours(2));
        await rig.SweepAsync();
        Assert.Equal(AlertStates.Open, Db.Only(atm, cond).State);
        Assert.Equal(ch, Assert.Single(Db.Outbox(a.AlertId)).ChannelId);
    }

    [SqlFact]
    public async Task Notifications_follow_the_channel_filters_and_resolution_goes_only_to_those_already_told()
    {
        var atm = Db.SeedAtm();
        var cond = Cond();
        Db.Rule(cond, cond, v => v["CriticalityUplift"] = false);
        var told = Db.Channel(minSeverity: Sev.Major);
        var critical = Db.Channel(minSeverity: Sev.Critical);
        var elsewhere = Db.Channel(region: "Nowhere-" + Guid.NewGuid().ToString("N")[..6]);
        var quietOnResolve = Db.Channel(minSeverity: Sev.Major, resolve: false);
        var rig = new Rig();
        await rig.ReloadAsync();
        await rig.RaiseAsync(atm, atm.DeviceA, cond, Sev.Major);
        var a = Db.Only(atm, cond);
        Assert.Equal(new[] { told, quietOnResolve }.Order().ToArray(), Db.Outbox(a.AlertId).Select(o => o.ChannelId).Order().ToArray());
        Assert.DoesNotContain(Db.Outbox(a.AlertId), o => o.ChannelId == critical || o.ChannelId == elsewhere);

        var payload = JsonDocument.Parse(Db.Outbox(a.AlertId)[0].Payload).RootElement;
        Assert.Equal((atm.TerminalId, atm.Region, "Major", "Open", "Raised"), (payload.GetProperty("terminalId").GetString(), payload.GetProperty("region").GetString(), payload.GetProperty("severity").GetString(), payload.GetProperty("state").GetString(), payload.GetProperty("kind").GetString()));

        await rig.ClearAsync(atm, atm.DeviceA, cond);
        rig.Advance(TimeSpan.FromSeconds(61));
        await rig.SweepAsync();
        var resolved = Db.Outbox(a.AlertId).Where(o => o.Kind == "Resolved").ToList();
        Assert.Equal(told, Assert.Single(resolved).ChannelId);   // not the channel that opted out, not those never told
    }

    [SqlFact]
    public async Task An_unacknowledged_alert_escalates_level_by_level_and_an_acknowledgement_stops_it()
    {
        var atm = Db.SeedAtm();
        var cond = Cond();
        Db.Rule(cond, cond, v => v["CriticalityUplift"] = false);
        var first = Db.Channel(raise: true);
        var duty = Db.Channel(minSeverity: Sev.Critical, raise: false);
        var boss = Db.Channel(minSeverity: Sev.Critical, raise: false);
        Db.Step(Sev.Major, 1, 15, duty);
        Db.Step(Sev.Major, 2, 30, boss);
        var rig = new Rig();
        await rig.ReloadAsync();
        await rig.RaiseAsync(atm, atm.DeviceA, cond, Sev.Major);
        var a = Db.Only(atm, cond);
        Assert.Equal([first], Db.Outbox(a.AlertId).Select(o => o.ChannelId).ToArray());

        rig.Advance(TimeSpan.FromMinutes(14));
        await rig.SweepAsync();
        Assert.Single(Db.Outbox(a.AlertId));

        rig.Advance(TimeSpan.FromMinutes(2));
        await rig.SweepAsync();
        var level1 = Db.Outbox(a.AlertId).Single(o => o.Kind == "Escalated");
        Assert.Equal((duty, (byte)1), (level1.ChannelId, level1.Level));   // reaches the step's channel although its own minimum is higher than the alert
        Assert.Equal(AlertActions.Escalated, Db.History(a.AlertId)[^1].Action);

        rig.Advance(TimeSpan.FromMinutes(31));
        await rig.SweepAsync();
        Assert.Equal([1, 2], Db.Outbox(a.AlertId).Where(o => o.Kind == "Escalated").Select(o => (int)o.Level).Order().ToArray());
        Assert.Null(Db.Scalar<DateTime?>("SELECT NextEscalationUtc FROM alr.AlertEngineState WHERE AlertId = @a", ("@a", a.AlertId)));   // ladder ends
        await rig.SweepAsync();
        Assert.Equal(2, Db.Outbox(a.AlertId).Count(o => o.Kind == "Escalated"));   // nothing more, nothing repeated

        // a second alert is acknowledged by an operator before its level is due
        var atm2 = Db.SeedAtm();
        await rig.RaiseAsync(atm2, atm2.DeviceA, cond, Sev.Major);
        var b = Db.Only(atm2, cond);
        Db.Exec("UPDATE alr.Alerts SET State = 2, AcknowledgedUtc = SYSUTCDATETIME(), AcknowledgedBy = N'op' WHERE AlertId = @a", ("@a", b.AlertId));
        rig.Advance(TimeSpan.FromHours(2));
        await rig.SweepAsync();
        Assert.DoesNotContain(Db.Outbox(b.AlertId), o => o.Kind == "Escalated");
        Assert.Null(Db.Scalar<DateTime?>("SELECT NextEscalationUtc FROM alr.AlertEngineState WHERE AlertId = @a", ("@a", b.AlertId)));
    }

    [SqlFact]
    public async Task An_operator_suppression_ends_when_its_time_is_up()
    {
        var atm = Db.SeedAtm();
        var cond = Cond();
        Db.Rule(cond, cond);
        var ch = Db.Channel();
        var rig = new Rig();
        await rig.ReloadAsync();
        await rig.RaiseAsync(atm, atm.DeviceA, cond);
        var a = Db.Only(atm, cond);
        Db.Exec("UPDATE alr.Alerts SET State = 3, SuppressedUntilUtc = @u WHERE AlertId = @a", ("@u", rig.Now.AddMinutes(10)), ("@a", a.AlertId));
        rig.Advance(TimeSpan.FromMinutes(9));
        await rig.SweepAsync();
        Assert.Equal(AlertStates.Suppressed, Db.Only(atm, cond).State);
        rig.Advance(TimeSpan.FromMinutes(2));
        await rig.SweepAsync();
        Assert.Equal(AlertStates.Open, Db.Only(atm, cond).State);
        Assert.Contains(Db.Outbox(a.AlertId), o => o.Kind == "Released" && o.ChannelId == ch);
        Assert.Equal("Suppression period ended.", Db.History(a.AlertId)[^1].Notes);
    }

    [SqlFact]
    public async Task An_old_event_is_recorded_without_waking_anyone()
    {
        var atm = Db.SeedAtm();
        var cond = Cond();
        Db.Rule(cond, cond);
        Db.Channel();
        var rig = new Rig();
        await rig.ReloadAsync();
        await rig.RaiseAsync(atm, atm.DeviceA, cond, occurred: rig.Now.AddHours(-3), replayed: true);
        var a = Db.Only(atm, cond);
        Assert.Equal(AlertStates.Open, a.State);
        Assert.Empty(Db.Outbox(a.AlertId));
        Assert.Contains("not announced", Db.History(a.AlertId)[0].Notes);
    }

    [SqlFact]
    public async Task An_event_that_collides_with_a_hand_made_alert_is_skipped_and_the_engine_carries_on()
    {
        var atm = Db.SeedAtm();
        var cond = Cond();
        Db.Rule(cond, cond);
        Db.Exec("INSERT alr.Alerts (AtmId, DeviceId, AlertType, Title, Severity, State, FirstSeenUtc, LastSeenUtc) VALUES (@a, @d, @t, N'by hand', 3, 1, SYSUTCDATETIME(), SYSUTCDATETIME())", ("@a", atm.AtmId), ("@d", atm.DeviceA), ("@t", cond));
        var rig = new Rig();
        await rig.ReloadAsync();
        await rig.RaiseAsync(atm, atm.DeviceA, cond);
        await rig.RaiseAsync(atm, atm.DeviceB, cond);   // the next event is still processed
        Assert.Equal(2, Db.Alerts(atm, cond).Count);
        Assert.Equal("by hand", Db.Scalar<string>("SELECT Title FROM alr.Alerts WHERE AtmId = @a AND DeviceId = @d", ("@a", atm.AtmId), ("@d", atm.DeviceA)));
        Assert.Equal(0, await rig.FeedAsync());
    }

    [SqlFact]
    public async Task A_silent_atm_raises_an_offline_alert_that_resolves_when_heartbeats_return()
    {
        var atm = Db.SeedAtm();
        var rig = new Rig();
        Db.Channel();
        await rig.ReloadAsync();
        rig.Store.Silent.Add(atm.AtmId);
        await rig.SweepAsync();
        var a = Db.Only(atm, "AtmOffline");
        Assert.Equal((AlertStates.Open, Sev.Critical), (a.State, a.Severity));
        Assert.Single(Db.Outbox(a.AlertId));

        await rig.SweepAsync();   // still silent: no second alert, no repeat
        Assert.Single(Db.Alerts(atm, "AtmOffline"));
        Assert.Single(Db.Outbox(a.AlertId));

        rig.Store.Silent.Clear();   // heartbeats are back
        await rig.SweepAsync();
        Assert.Equal(AlertStates.Open, Db.Only(atm, "AtmOffline").State);   // held for the hold period first
        rig.Advance(TimeSpan.FromSeconds(61));
        await rig.SweepAsync();
        Assert.Equal(AlertStates.Resolved, Db.Only(atm, "AtmOffline").State);
        Assert.Contains(Db.Outbox(a.AlertId), o => o.Kind == "Resolved");
    }

    [SqlFact]
    public async Task When_a_large_share_of_the_fleet_goes_silent_at_once_no_offline_alerts_are_raised()
    {
        var atm = Db.SeedAtm();
        var rig = new Rig();
        await rig.ReloadAsync();
        rig.Store.ActiveAtms = 40;
        rig.Store.Silent.AddRange(Enumerable.Range(0, 24).Select(i => 2_000_000_000 + i));
        rig.Store.Silent.Add(atm.AtmId);
        await rig.SweepAsync();
        Assert.Empty(Db.Alerts(atm, "AtmOffline"));
        Assert.True(rig.Status.Snapshot().MassSilence);

        rig.Store.Silent.Clear();
        rig.Store.Silent.Add(atm.AtmId);   // back to a single silent ATM
        await rig.SweepAsync();
        Assert.Single(Db.Alerts(atm, "AtmOffline"));
        Assert.False(rig.Status.Snapshot().MassSilence);
    }

    [SqlFact]
    public async Task Rules_can_be_switched_off_and_the_engine_picks_that_up_on_reload()
    {
        var atm = Db.SeedAtm();
        var cond = Cond();
        var rule = Db.Rule(cond, cond);
        var rig = new Rig();
        await rig.ReloadAsync();
        Db.Exec("UPDATE alr.AlertRules SET Enabled = 0 WHERE RuleId = @r", ("@r", rule));
        await rig.ReloadAsync();
        await rig.RaiseAsync(atm, atm.DeviceA, cond);
        Assert.Empty(Db.Alerts(atm, cond));
    }

    [SqlFact]
    public async Task The_leadership_lock_admits_one_holder_and_passes_on_when_the_holder_disconnects()
    {
        await using var first = new Microsoft.Data.SqlClient.SqlConnection(AlertEngineService.LockConnectionString(TestDb.Worker!));
        await using var second = new Microsoft.Data.SqlClient.SqlConnection(AlertEngineService.LockConnectionString(TestDb.Worker!));
        await first.OpenAsync();
        await second.OpenAsync();
        Assert.True(await AlertEngineService.TryLockAsync(first, default));
        Assert.True(await AlertEngineService.StillHoldsLockAsync(first, default));
        Assert.False(await AlertEngineService.TryLockAsync(second, default));
        Assert.False(await AlertEngineService.StillHoldsLockAsync(second, default));
        await first.DisposeAsync();   // the leader's node dies; the server notices the closed connection a moment later
        var taken = false;
        for (var i = 0; i < 50 && !taken; i++)
        {
            taken = await AlertEngineService.TryLockAsync(second, default);
            if (!taken)
            {
                await Task.Delay(100);
            }
        }

        Assert.True(taken);
    }

    [SqlFact]
    public async Task The_running_service_drives_the_whole_loop_on_its_own()
    {
        var atm = Db.SeedAtm();
        var cond = Cond();
        Db.Rule(cond, cond);
        var rig = new Rig(o => { o.PollInterval = TimeSpan.FromMilliseconds(20); o.SweepInterval = TimeSpan.FromMilliseconds(50); });
        await rig.ReloadAsync();
        var live = new AlertProcessor(rig.Store, Microsoft.Extensions.Options.Options.Create(rig.Options), TimeProvider.System, rig.Sink, rig.Status, Microsoft.Extensions.Logging.Abstractions.NullLogger<AlertProcessor>.Instance);
        var svc = new AlertEngineService(TestDb.Worker!, live, Microsoft.Extensions.Options.Options.Create(rig.Options), rig.Status, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<AlertEngineService>.Instance);
        var alerts = Db.Alerts(atm, cond);
        Assert.Empty(alerts);
        // the service uses the real clock, so events are stamped with it
        await svc.StartAsync(default);
        try
        {
            await Eventually(() => rig.Status.Snapshot().IsLeader);
            Db.Event(atm, atm.DeviceA, "ConditionRaised", cond, 4, DateTime.UtcNow, DateTime.UtcNow);
            await Eventually(() => Db.Alerts(atm, cond).Count == 1);
            await Eventually(() => rig.Status.Snapshot().LastCycleUtc is not null);   // the cycle that created the alert finishes a moment later
        }
        finally
        {
            await svc.StopAsync(default);
        }

        Assert.False(rig.Status.Snapshot().IsLeader);
    }

    internal static async Task Eventually(Func<bool> condition, int ms = 15000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condition() && DateTime.UtcNow < until)
        {
            await Task.Delay(25);
        }

        Assert.True(condition(), "condition not met in time");
    }
}
