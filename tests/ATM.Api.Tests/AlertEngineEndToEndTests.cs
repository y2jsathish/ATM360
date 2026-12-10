using System.Net;
using Atm360.Alerting.Engine;
using Atm360.Api.Contracts;
using Atm360.Api.Services;
using Atm360.Health.Engine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Tests;

/// <summary>An agent's event goes in through the ingest API; the alert engine raises the alert; an operator works it through the API.</summary>
public class AlertEngineEndToEndTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>Acts only on the ATM a test created, so another engine run by a test at the same time never touches it.</summary>
    private sealed class OneAtmStore(string cs, string checkpoint, int atmId) : AlertStore(cs, checkpoint)
    {
        protected override bool IsInScope(int id) => id == atmId;
        protected override int? OnlyAtmId => atmId;
    }

    private sealed class OneAtmHealthStore(string cs, int atmId) : HealthStore(cs)
    {
        protected override IReadOnlyCollection<int>? OnlyAtmIds => [atmId];
    }

    private sealed class RecordingNotifier : IDashboardNotifier
    {
        public List<AlertDto> Pushed { get; } = [];

        public Task AlertChangedAsync(string terminalId, string region, byte vendorType, AlertDto alert, CancellationToken ct)
        {
            lock (Pushed)
            {
                Pushed.Add(alert);
            }

            return Task.CompletedTask;
        }

        public Task EventsAcceptedAsync(string terminalId, string region, byte vendorType, IReadOnlyList<EventDto> events, CancellationToken ct) => Task.CompletedTask;

        public Task AtmStatusChangedAsync(string terminalId, string region, byte vendorType, AtmStatusChangedDto change, CancellationToken ct) => Task.CompletedTask;
    }

    private static IngestEventDto Evt(long seq, string type, string condition, int severity) => new()
    {
        EventId = Guid.NewGuid(), Sequence = seq, OccurredUtc = DateTimeOffset.UtcNow.AddSeconds(-2), DeviceId = "CashDispenser", DeviceClass = "CashDispenser", EventClass = 5, EventType = type, Severity = severity,
        Attributes = new Dictionary<string, string> { ["condition"] = condition, ["detail"] = "cassette 1 below threshold" },
    };

    private static async Task Send(HttpClient agent, string terminal, params IngestEventDto[] events) =>
        Assert.Equal(HttpStatusCode.OK, (await agent.PostJsonAsync("/api/v1/ingest/events", new { terminalId = terminal, events })).StatusCode);

    [SqlFact]
    public async Task A_cash_low_event_becomes_an_alert_the_dashboard_hears_about_and_an_operator_can_work_without_losing_the_race_silently()
    {
        var atm = Db.SeedAtm(Db.Unique("R"), 1);
        var checkpoint = "e2e-" + Guid.NewGuid().ToString("N")[..10];
        Db.Exec("INSERT alr.EngineCheckpoint (Name, ReceivedUtc, EventId) VALUES (@n, DATEADD(MINUTE, -1, SYSUTCDATETIME()), '00000000-0000-0000-0000-000000000000')", ("@n", checkpoint));
        var notifier = new RecordingNotifier();
        var clock = new Clock(DateTimeOffset.UtcNow);
        var options = new AlertingOptions { Enabled = true, CheckpointName = checkpoint, SettleDelay = TimeSpan.Zero, SilentSweepInterval = TimeSpan.FromDays(1) };
        var store = new OneAtmStore(TestDb.ConnectionString!, checkpoint, atm.AtmId);
        var sink = new HubAlertSink(f.Services.GetRequiredService<IServiceScopeFactory>(), notifier);
        var engine = new AlertProcessor(store, Options.Create(options), clock, sink, new EngineStatus(), NullLogger<AlertProcessor>.Instance);
        var agent = f.AgentClient(atm.TerminalId);

        await Send(agent, atm.TerminalId, Evt(1, "ConditionRaised", "CashLow", 4));
        clock.Advance(TimeSpan.FromSeconds(3));
        await engine.FeedAsync(default);

        var alertUid = Db.Scalar<Guid>("SELECT AlertUid FROM alr.Alerts WHERE AtmId = @a AND AlertType = 'CashLow'", ("@a", atm.AtmId));
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM alr.Alerts WHERE AtmId = @a", ("@a", atm.AtmId)));
        Assert.Contains(notifier.Pushed, a => a.AlertId == alertUid && a.State == "Open");   // live feed
        var operatorClient = f.ClientFor("olivia", ["Operator"], regions: [atm.Region]);
        var read = await operatorClient.GetAsync($"/api/v1/alerts/{alertUid}");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var detail = await read.ReadAsync<AlertDetailDto>();
        var dto = detail.Alert;
        Assert.Equal("system:alert-engine", detail.History[0].Actor);   // the history says who raised it
        Assert.Equal(("CashLow", "Major", "Open"), (dto.AlertType, dto.Severity, dto.State));   // severity 4 at a Standard site, as the matrix says
        Assert.Equal(atm.TerminalId, dto.TerminalId);

        // the engine changes the alert (another occurrence) after the operator has read it: the operator's tag is stale
        await Send(agent, atm.TerminalId, Evt(2, "ConditionRaised", "CashLow", 4));
        clock.Advance(TimeSpan.FromSeconds(3));
        await engine.FeedAsync(default);
        Assert.Equal(2, Db.Scalar<int>("SELECT OccurrenceCount FROM alr.Alerts WHERE AlertUid = @u", ("@u", alertUid)));
        var stale = await operatorClient.PostJsonAsync($"/api/v1/alerts/{alertUid}/acknowledge", null, read.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        var fresh = await operatorClient.GetAsync($"/api/v1/alerts/{alertUid}");
        Assert.Equal(2, (await fresh.ReadAsync<AlertDetailDto>()).Alert.OccurrenceCount);
        Assert.Equal(HttpStatusCode.OK, (await operatorClient.PostJsonAsync($"/api/v1/alerts/{alertUid}/acknowledge", new { note = "on my way" }, fresh.Headers.ETag!.Tag)).StatusCode);

        // a further occurrence does not undo the acknowledgement
        await Send(agent, atm.TerminalId, Evt(3, "ConditionRaised", "CashLow", 4));
        clock.Advance(TimeSpan.FromSeconds(3));
        await engine.FeedAsync(default);
        var acked = (await (await operatorClient.GetAsync($"/api/v1/alerts/{alertUid}")).ReadAsync<AlertDetailDto>()).Alert;
        Assert.Equal(("Acknowledged", 3), (acked.State, acked.OccurrenceCount));

        // the device reports the cash is topped up; the alert resolves itself after the hold
        await Send(agent, atm.TerminalId, Evt(4, "ConditionCleared", "CashLow", 1));
        clock.Advance(TimeSpan.FromSeconds(3));
        await engine.FeedAsync(default);
        clock.Advance(TimeSpan.FromSeconds(90));
        await engine.SweepAsync(default);
        var done = (await (await operatorClient.GetAsync($"/api/v1/alerts/{alertUid}")).ReadAsync<AlertDetailDto>()).Alert;
        var diag = Db.Scalar<string>("SELECT CONCAT('clear=', CONVERT(VARCHAR(30), s.ClearReportedUtc, 121), ' last=', CONVERT(VARCHAR(30), a.LastSeenUtc, 121), ' cursor=', (SELECT CONVERT(VARCHAR(30), ReceivedUtc, 121) FROM alr.EngineCheckpoint WHERE Name = @n), ' hist=', (SELECT STRING_AGG(CONCAT(Action, '@', CONVERT(VARCHAR(30), AtUtc, 121)), ';') FROM alr.AlertHistory WHERE AlertId = a.AlertId), ' events=', (SELECT STRING_AGG(CONCAT(EventType, '@', CONVERT(VARCHAR(30), OccurredUtc, 121), '/', CONVERT(VARCHAR(30), ReceivedUtc, 121)), ';') FROM evt.HardwareEvents WHERE AtmId = a.AtmId)) FROM alr.Alerts a LEFT JOIN alr.AlertEngineState s ON s.AlertId = a.AlertId WHERE a.AlertUid = @u", ("@u", alertUid), ("@n", checkpoint));
        Assert.True(done.State == "Resolved", diag);
        Assert.Contains(notifier.Pushed, a => a.AlertId == alertUid && a.State == "Resolved");
        Assert.Equal(new[] { "Raised", "OccurrenceAdded", "Acknowledged", "OccurrenceAdded", "AutoResolved" }.Length,
            Db.Scalar<int>("SELECT COUNT(*) FROM alr.AlertHistory h JOIN alr.Alerts a ON a.AlertId = h.AlertId WHERE a.AlertUid = @u", ("@u", alertUid)));
    }

    [SqlFact]
    public async Task An_alert_resolved_by_an_operator_is_reopened_not_duplicated_if_the_problem_returns_inside_the_flap_window()
    {
        var atm = Db.SeedAtm(Db.Unique("R"), 1);
        var checkpoint = "e2e-" + Guid.NewGuid().ToString("N")[..10];
        Db.Exec("INSERT alr.EngineCheckpoint (Name, ReceivedUtc, EventId) VALUES (@n, DATEADD(MINUTE, -1, SYSUTCDATETIME()), '00000000-0000-0000-0000-000000000000')", ("@n", checkpoint));
        var clock = new Clock(DateTimeOffset.UtcNow);
        var engine = new AlertProcessor(new OneAtmStore(TestDb.ConnectionString!, checkpoint, atm.AtmId), Options.Create(new AlertingOptions { Enabled = true, CheckpointName = checkpoint, SettleDelay = TimeSpan.Zero, SilentSweepInterval = TimeSpan.FromDays(1) }), clock, new NullAlertChangeSink(), new EngineStatus(), NullLogger<AlertProcessor>.Instance);
        var agent = f.AgentClient(atm.TerminalId);
        await Send(agent, atm.TerminalId, Evt(1, "ConditionRaised", "PaperOut", 4));
        clock.Advance(TimeSpan.FromSeconds(3));
        await engine.FeedAsync(default);
        var uid = Db.Scalar<Guid>("SELECT AlertUid FROM alr.Alerts WHERE AtmId = @a AND AlertType = 'PaperOut'", ("@a", atm.AtmId));

        var op = f.ClientFor("olivia", ["Operator"], regions: [atm.Region]);
        Assert.Equal(HttpStatusCode.OK, (await op.PostJsonAsync($"/api/v1/alerts/{uid}/resolve", new { reason = "paper loaded" })).StatusCode);

        await Send(agent, atm.TerminalId, Evt(2, "ConditionRaised", "PaperOut", 4));
        clock.Advance(TimeSpan.FromSeconds(3));
        await engine.FeedAsync(default);
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM alr.Alerts WHERE AtmId = @a AND AlertType = 'PaperOut'", ("@a", atm.AtmId)));   // the same alert, not a second one
        Assert.Equal(1, Db.Scalar<int>("SELECT State FROM alr.Alerts WHERE AlertUid = @u", ("@u", uid)));
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM alr.AlertHistory h JOIN alr.Alerts a ON a.AlertId = h.AlertId WHERE a.AlertUid = @u AND h.Action = 10", ("@u", uid)));   // Reopened
    }
    [SqlFact]
    public async Task An_event_from_the_agent_ends_up_as_a_health_score_an_operator_can_read_and_it_recovers_when_the_device_clears()
    {
        var atm = Db.SeedAtm(Db.Unique("H"), 1);
        var checkpoint = "e2e-" + Guid.NewGuid().ToString("N")[..10];
        Db.Exec("INSERT alr.EngineCheckpoint (Name, ReceivedUtc, EventId) VALUES (@n, DATEADD(MINUTE, -1, SYSUTCDATETIME()), '00000000-0000-0000-0000-000000000000')", ("@n", checkpoint));
        Db.Exec("DELETE core.ATMHealth WHERE AtmId = @a", ("@a", atm.AtmId));
        var clock = new Clock(DateTimeOffset.UtcNow);
        var alerts = new AlertProcessor(new OneAtmStore(TestDb.ConnectionString!, checkpoint, atm.AtmId), Options.Create(new AlertingOptions { Enabled = true, CheckpointName = checkpoint, SettleDelay = TimeSpan.Zero, SilentSweepInterval = TimeSpan.FromDays(1) }), clock, new NullAlertChangeSink(), new EngineStatus(), NullLogger<AlertProcessor>.Instance);
        var health = new HealthProcessor(new OneAtmHealthStore(TestDb.ConnectionString!, atm.AtmId), Options.Create(new HealthScoringOptions { Enabled = true }), clock, new HealthStatus(), NullLogger<HealthProcessor>.Instance);
        var agent = f.AgentClient(atm.TerminalId);
        var op = f.ClientFor("olivia", ["Operator"], regions: [atm.Region]);

        async Task<HealthDto> ReadHealth() => (await (await op.GetAsync($"/api/v1/atms/{atm.TerminalId}")).ReadAsync<AtmDetailDto>()).Health!;

        await health.RunCycleAsync(default);
        var before = await ReadHealth();
        Assert.True(before is { State: "Healthy", Overall: 100 }, System.Text.Json.JsonSerializer.Serialize(before));

        await Send(agent, atm.TerminalId, Evt(1, "ConditionRaised", "CashEmpty", 4));
        clock.Advance(TimeSpan.FromSeconds(3));
        await alerts.FeedAsync(default);
        clock.Advance(TimeSpan.FromSeconds(3));
        await health.RunCycleAsync(default);
        var during = await ReadHealth();
        Assert.Equal("Degraded", during.State);      // a Major alert caps the ATM at Degraded
        Assert.Equal(75, during.Cash);                // and the cash category carries the cause
        Assert.Equal(100, during.Device);
        Assert.True(during.Overall <= 79);

        await Send(agent, atm.TerminalId, Evt(2, "ConditionCleared", "CashEmpty", 1));
        clock.Advance(TimeSpan.FromSeconds(3));
        await alerts.FeedAsync(default);
        clock.Advance(TimeSpan.FromSeconds(90));
        await alerts.SweepAsync(default);
        clock.Advance(TimeSpan.FromSeconds(3));
        Db.Exec("UPDATE core.Heartbeat SET LastSeenUtc = @t WHERE AtmId = @a", ("@t", clock.GetUtcNow().UtcDateTime), ("@a", atm.AtmId));   // the agent is still beating; only the test's clock jumped
        await health.RunCycleAsync(default);
        var after = await ReadHealth();
        Assert.Equal(("Healthy", 100), (after.State, after.Overall));
        Assert.True(Db.Scalar<int>("SELECT COUNT(*) FROM core.ATMHealthHistory WHERE AtmId = @a", ("@a", atm.AtmId)) >= 3);   // first score, Degraded, Healthy
    }
}
