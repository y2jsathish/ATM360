using System.Net;
using Atm360.Alerting;
using Atm360.Alerting.Engine;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Atm360.Alerting.Tests;

[Collection("engine")]
public class DispatchTests
{
    public DispatchTests()
    {
        Db.CleanChannels();
        Db.Exec("DELETE alr.NotificationOutbox");   // the dispatcher takes any due row, so leftovers from earlier runs must not be there
    }

    private sealed class Setup
    {
        public required Rig Rig { get; init; }

        public required Db.Atm Atm { get; init; }

        public required long AlertId { get; init; }

        public required FakeSmtp Smtp { get; init; }

        public required FakeHandler Hook { get; set; }

        public int EmailChannel { get; init; }

        public int HookChannel { get; init; }
    }

    private static async Task<Setup> Arrange(Func<HttpRequestMessage, string, HttpResponseMessage>? hook = null)
    {
        var atm = Db.SeedAtm();
        var cond = Db.Unique("C");
        Db.Rule(cond, cond);
        var email = Db.Channel("Email", target: "ops@example.com");
        var web = Db.Channel("Webhook", secret: "siem");
        var rig = new Rig();
        await rig.ReloadAsync();
        await rig.RaiseAsync(atm, atm.DeviceA, cond, Sev.Major);
        var a = Db.Only(atm, cond);
        return new Setup { Rig = rig, Atm = atm, AlertId = a.AlertId, Smtp = new FakeSmtp(), Hook = new FakeHandler(hook ?? ((_, _) => new HttpResponseMessage(HttpStatusCode.OK))), EmailChannel = email, HookChannel = web };
    }

    private static NotificationDispatcher Dispatcher(Setup s, Action<AlertingOptions>? cfg = null)
    {
        var o = new AlertingOptions { Smtp = new SmtpOptions { Host = "smtp.example.com", From = "atm360@example.com" } };
        o.Dispatch.Parallelism = 1;
        cfg?.Invoke(o);
        var opts = Options.Create(o);
        INotificationSender[] senders = [new EmailSender(s.Smtp, opts), new WebhookSender(new HttpClient(s.Hook), new Secrets(("siem", "k")), s.Rig.Clock)];
        return new NotificationDispatcher(s.Rig.Store, senders, opts, s.Rig.Clock, NullLogger<NotificationDispatcher>.Instance, () => 0.5);
    }

    [SqlFact]
    public async Task Queued_notifications_are_sent_once_and_marked_sent()
    {
        var s = await Arrange();
        var d = Dispatcher(s);
        Assert.Equal(2, await d.RunOnceAsync(default));
        var rows = Db.Outbox(s.AlertId);
        Assert.All(rows, r => Assert.Equal((byte)2, r.Status));
        Assert.All(rows, r => Assert.Equal(1, r.Attempts));
        Assert.Single(s.Smtp.Sent);
        Assert.Single(s.Hook.Calls);
        Assert.Contains("X-ATM360-Signature", s.Hook.Calls[0].Request.Headers.Select(h => h.Key));
        Assert.NotNull(Db.Scalar<DateTime?>("SELECT SentUtc FROM alr.NotificationOutbox WHERE AlertId = @a AND ChannelId = @c", ("@a", s.AlertId), ("@c", s.EmailChannel)));
        Assert.Equal(0, await d.RunOnceAsync(default));   // nothing is sent twice
        Assert.Single(s.Smtp.Sent);
    }

    [SqlFact]
    public async Task A_temporary_failure_is_retried_later_with_a_growing_delay_until_it_works()
    {
        var calls = 0;
        var s = await Arrange((_, _) => new HttpResponseMessage(++calls < 3 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));
        var d = Dispatcher(s);
        await d.RunOnceAsync(default);
        var hook = Db.Outbox(s.AlertId).Single(o => o.ChannelId == s.HookChannel);
        Assert.Equal(((byte)1, 1, "HTTP 503"), (hook.Status, hook.Attempts, hook.LastError));
        var firstWait = hook.NextAttemptUtc - s.Rig.Now;
        Assert.InRange(firstWait.TotalSeconds, 14, 31);

        Assert.Equal(0, await d.RunOnceAsync(default));   // not due yet
        s.Rig.Advance(TimeSpan.FromMinutes(1));
        await d.RunOnceAsync(default);
        hook = Db.Outbox(s.AlertId).Single(o => o.ChannelId == s.HookChannel);
        Assert.Equal(((byte)1, 2), (hook.Status, hook.Attempts));
        Assert.True(hook.NextAttemptUtc - s.Rig.Now > firstWait);   // the wait grew

        s.Rig.Advance(TimeSpan.FromMinutes(10));
        await d.RunOnceAsync(default);
        hook = Db.Outbox(s.AlertId).Single(o => o.ChannelId == s.HookChannel);
        Assert.Equal(((byte)2, 3, null), (hook.Status, hook.Attempts, string.IsNullOrEmpty(hook.LastError) ? null : hook.LastError));
    }

    [SqlFact]
    public async Task A_final_refusal_gives_up_at_once_and_leaves_an_audit_record()
    {
        var s = await Arrange((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));
        await Dispatcher(s).RunOnceAsync(default);
        var hook = Db.Outbox(s.AlertId).Single(o => o.ChannelId == s.HookChannel);
        Assert.Equal(((byte)3, 1, "HTTP 404"), (hook.Status, hook.Attempts, hook.LastError));
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM aud.AuditLog WHERE Action = 'NotificationFailed' AND EntityType = 'Alert' AND EntityId = @id", ("@id", s.AlertId.ToString())));
        Assert.Equal((byte)2, Db.Outbox(s.AlertId).Single(o => o.ChannelId == s.EmailChannel).Status);   // the other channel is unaffected
    }

    [SqlFact]
    public async Task Retries_run_out_and_the_notification_is_abandoned()
    {
        var s = await Arrange((_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var d = Dispatcher(s, o => o.Dispatch.MaxAttempts = 2);
        await d.RunOnceAsync(default);
        s.Rig.Advance(TimeSpan.FromMinutes(5));
        await d.RunOnceAsync(default);
        var hook = Db.Outbox(s.AlertId).Single(o => o.ChannelId == s.HookChannel);
        Assert.Equal(((byte)3, 2), (hook.Status, hook.Attempts));
        s.Rig.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, await d.RunOnceAsync(default));   // abandoned means abandoned
    }

    [SqlFact]
    public async Task A_notification_whose_channel_was_switched_off_is_not_sent()
    {
        var s = await Arrange();
        Db.Exec("UPDATE alr.NotificationChannels SET Enabled = 0 WHERE ChannelId = @c", ("@c", s.HookChannel));
        await Dispatcher(s).RunOnceAsync(default);
        var hook = Db.Outbox(s.AlertId).Single(o => o.ChannelId == s.HookChannel);
        Assert.Equal(((byte)3, "The channel was removed or disabled."), (hook.Status, hook.LastError));
        Assert.Empty(s.Hook.Calls);
    }

    [SqlFact]
    public async Task A_claimed_notification_is_leased_so_a_second_node_cannot_take_it_until_the_lease_ends()
    {
        var s = await Arrange();
        var now = s.Rig.Now;
        var first = await s.Rig.Store.ClaimAsync(10, now, TimeSpan.FromMinutes(2), default);
        Assert.Equal(2, first.Count);
        Assert.Empty(await s.Rig.Store.ClaimAsync(10, now.AddSeconds(30), TimeSpan.FromMinutes(2), default));   // another node, mid-lease
        var again = await s.Rig.Store.ClaimAsync(10, now.AddMinutes(3), TimeSpan.FromMinutes(2), default);       // the first node died
        Assert.Equal(2, again.Count);
        Assert.All(again, n => Assert.Equal(2, n.Attempts));
    }

    [SqlFact]
    public async Task Two_dispatchers_never_send_the_same_notification()
    {
        var s = await Arrange();
        var a = Dispatcher(s);
        var b = Dispatcher(s);
        await Task.WhenAll(a.RunOnceAsync(default), b.RunOnceAsync(default));
        Assert.Single(s.Smtp.Sent);
        Assert.Single(s.Hook.Calls);
    }

    private static AlertingHealthCheck Health(Rig rig, EngineStatus status) =>
        new(status, rig.Store, Options.Create(rig.Options), rig.Clock);

    private static Task<HealthCheckResult> Check(AlertingHealthCheck h) => h.CheckHealthAsync(new HealthCheckContext());

    [SqlFact]
    public async Task Health_is_unhealthy_when_the_leader_stalls_degraded_when_notifications_are_stuck_and_healthy_otherwise()
    {
        var rig = new Rig();
        var status = new EngineStatus();
        var h = Health(rig, status);
        Assert.Equal(HealthStatus.Healthy, (await Check(h)).Status);   // standby, empty outbox

        status.Update(s => s with { IsLeader = true, LastCycleUtc = rig.Now });
        Assert.Equal(HealthStatus.Healthy, (await Check(h)).Status);
        rig.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(HealthStatus.Unhealthy, (await Check(h)).Status);   // leader has not cycled for five minutes
        status.Update(s => s with { LastCycleUtc = rig.Now });

        status.Update(s => s with { MassSilence = true });
        Assert.Equal(HealthStatus.Degraded, (await Check(h)).Status);
        status.Update(s => s with { MassSilence = false });

        var setup = await Arrange();
        Db.Exec("UPDATE alr.NotificationOutbox SET NextAttemptUtc = @n WHERE AlertId = @a", ("@n", setup.Rig.Now.AddMinutes(-30)), ("@a", setup.AlertId));
        var overdue = await Check(Health(setup.Rig, status));
        Assert.Equal(HealthStatus.Degraded, overdue.Status);
        Assert.Contains("overdue", overdue.Description);

        Db.Exec("UPDATE alr.NotificationOutbox SET Status = 3 WHERE AlertId = @a", ("@a", setup.AlertId));
        var dead = await Check(Health(setup.Rig, status));
        Assert.Equal(HealthStatus.Degraded, dead.Status);
        Assert.Contains("abandoned", dead.Description);

        Db.Exec("DELETE alr.NotificationOutbox");
        Assert.Equal(HealthStatus.Healthy, (await Check(Health(setup.Rig, status))).Status);
    }

    [SqlFact]
    public async Task A_worker_that_cannot_start_reports_unhealthy_with_the_reason()
    {
        var rig = new Rig();
        var status = new EngineStatus();
        status.Update(s => s with { LastError = "cannot connect" });
        var r = await Check(Health(rig, status));
        Assert.Equal(HealthStatus.Unhealthy, r.Status);
        Assert.Contains("cannot connect", r.Description);

        var broken = new AlertingHealthCheck(new EngineStatus(), new AlertStore("Server=localhost,1;Database=x;Connect Timeout=1;Encrypt=False"), Options.Create(rig.Options), rig.Clock);
        Assert.Equal(HealthStatus.Unhealthy, (await Check(broken)).Status);
    }

    [RoleFact]
    public void Each_login_can_do_exactly_what_its_role_allows()
    {
        // The API's login is kept away from where notifications go (webhook addresses are sensitive) but still reads alerts.
        foreach (var table in new[] { "alr.NotificationChannels", "alr.NotificationOutbox", "alr.EscalationSteps" })
        {
            var denied = Assert.Throws<SqlException>(() => Db.ScalarOn<int>(TestDb.Api!, $"SELECT COUNT(*) FROM {table}"));
            Assert.Equal(229, denied.Number);
        }

        Assert.True(Db.ScalarOn<int>(TestDb.Api!, "SELECT COUNT(*) FROM alr.Alerts") >= 0);
        Assert.True(Db.ScalarOn<int>(TestDb.Api!, "SELECT COUNT(*) FROM alr.AlertRules") >= 0);

        // The engine's login can write the alert tables but cannot delete alerts or touch the audit log directly.
        Assert.Equal(229, Assert.Throws<SqlException>(() => Db.ScalarOn<int>(TestDb.Worker!, "DELETE alr.Alerts WHERE 1 = 0")).Number);
        Assert.Equal(229, Assert.Throws<SqlException>(() => Db.ScalarOn<int>(TestDb.Worker!, "INSERT aud.AuditLog (OccurredUtc, AuditId, ActorType, Actor, Action, EntityType, PreviousHash, RowHash) VALUES (SYSUTCDATETIME(), -1, 'System', 'x', 'x', 'x', 0x00, 0x00)")).Number);
        Assert.Equal(229, Assert.Throws<SqlException>(() => Db.ScalarOn<int>(TestDb.Worker!, "UPDATE evt.HardwareEvents SET Severity = Severity WHERE 1 = 0")).Number);
        Assert.True(Db.ScalarOn<int>(TestDb.Worker!, "SELECT COUNT(*) FROM alr.NotificationOutbox") >= 0);
    }
}
