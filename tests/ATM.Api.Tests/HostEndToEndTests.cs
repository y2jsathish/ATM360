using System.Net;
using Atm360.Agent.HostMonitor;
using Atm360.Agent.Transport;
using Atm360.Alerting.Engine;
using Atm360.Api.Contracts;
using Atm360.EventProcessing;
using Atm360.Health.Engine;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Tests;

/// <summary>
/// The agent's host monitor (real collector, tracker and sender; scripted probes) reports a missing XFS manager. It travels as a ConditionRaised event
/// and a snapshot through the real API, becomes an alert (Phase 11), lowers the Service score (Phase 12), and recovers when the condition clears.
/// </summary>
public class HostEndToEndTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class OneAtmStore(string cs, string checkpoint, int atmId) : AlertStore(cs, checkpoint)
    {
        protected override bool IsInScope(int id) => id == atmId;
        protected override int? OnlyAtmId => atmId;
    }

    private sealed class OneAtmHealthStore(string cs, int atmId) : HealthStore(cs)
    {
        protected override IReadOnlyCollection<int>? OnlyAtmIds => [atmId];
    }

    private sealed class Probe : IHostProbe
    {
        public bool XfsInstalled = true;

        public string Name => "Scripted";

        public ProbeKind Kind => ProbeKind.Fast;

        public Task CaptureAsync(HostSnapshotDto into, CancellationToken ct)
        {
            into.XfsManager = new XfsManagerDto(XfsInstalled, XfsInstalled ? "3.30" : null, @"C:\Windows\System32\msxfs.dll");
            into.Bios = new BiosDto("Acme", "1.4.2", null, null, null);
            into.Os = new OsDto("Windows", "10", null, null, false);
            return Task.CompletedTask;
        }
    }

    private sealed class Sink : IEventSubmitter
    {
        public List<AtmEvent> Events { get; } = [];

        public bool Submit(AtmEvent e)
        {
            Events.Add(e);
            return true;
        }
    }

    private sealed class Source(HostMonitorService s) : IHostSnapshotSource
    {
        public HostReport? NextReport(DateTimeOffset now) => s.NextReport(now);

        public void Delivered(HostReport report) => s.Delivered(report);
    }

    [SqlFact]
    public async Task A_missing_xfs_manager_travels_from_the_agent_to_an_alert_and_a_lower_service_score_and_recovers()
    {
        var atm = Db.SeedAtm(Db.Unique("X"), 1);
        var checkpoint = "e2e-" + Guid.NewGuid().ToString("N")[..10];
        Db.Exec("INSERT alr.EngineCheckpoint (Name, ReceivedUtc, EventId) VALUES (@n, DATEADD(MINUTE, -1, SYSUTCDATETIME()), '00000000-0000-0000-0000-000000000000')", ("@n", checkpoint));
        Db.Exec("DELETE core.ATMHealth WHERE AtmId = @a", ("@a", atm.AtmId));
        var clock = new Clock(DateTimeOffset.UtcNow);
        var alerts = new AlertProcessor(new OneAtmStore(TestDb.ConnectionString!, checkpoint, atm.AtmId), Options.Create(new AlertingOptions { Enabled = true, CheckpointName = checkpoint, SettleDelay = TimeSpan.Zero, SilentSweepInterval = TimeSpan.FromDays(1) }), clock, new NullAlertChangeSink(), new EngineStatus(), NullLogger<AlertProcessor>.Instance);
        var health = new HealthProcessor(new OneAtmHealthStore(TestDb.ConnectionString!, atm.AtmId), Options.Create(new HealthScoringOptions { Enabled = true }), clock, new HealthStatus(), NullLogger<HealthProcessor>.Instance);

        var o = new HostMonitorOptions { Enabled = true, ClearAfter = TimeSpan.FromMinutes(1), ReportInterval = TimeSpan.FromMinutes(5) };
        var probe = new Probe();
        var sink = new Sink();
        var monitor = new HostMonitorService(atm.TerminalId, new HostSnapshotCollector([probe], o, clock), Options.Create(o), new AtmEventFactory(new EventAttributeSanitizer(new EventProcessingOptions())), sink, new HostMonitorStatus(), clock, NullLogger<HostMonitorService>.Instance);
        var sender = new HostSnapshotSender(() => new HttpIngestClient(f.AgentClient(atm.TerminalId)), new Source(monitor), Options.Create(new TransportOptions { TerminalId = atm.TerminalId }), clock, NullLogger<HostSnapshotSender>.Instance);
        var agent = f.AgentClient(atm.TerminalId);
        var op = f.ClientFor("olivia", ["Operator"], regions: [atm.Region]);
        long seq = 0;

        async Task Ship()
        {
            var batch = sink.Events.Select(e => EventMapper.ToDto(e with { Sequence = ++seq })).ToArray();
            sink.Events.Clear();
            if (batch.Length > 0)
            {
                var resp = await agent.PostJsonAsync("/api/v1/ingest/events", new { terminalId = atm.TerminalId, events = batch });
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Equal(batch.Length, (await resp.ReadAsync<IngestEventsResult>()).Accepted);
            }

            await sender.SendOnceAsync(default);
            clock.Advance(TimeSpan.FromSeconds(3));
        }

        async Task<HealthDto> ReadHealth() => (await (await op.GetAsync($"/api/v1/atms/{atm.TerminalId}")).ReadAsync<AtmDetailDto>()).Health!;

        // healthy computer: a snapshot arrives, nothing is raised
        await monitor.SampleOnceAsync(default);
        await Ship();
        await alerts.FeedAsync(default);
        await health.RunCycleAsync(default);
        var host = await (await op.GetAsync($"/api/v1/atms/{atm.TerminalId}/host")).ReadAsync<HostDto>();
        Assert.Equal("3.30", host.Snapshot.XfsManager!.Version);
        Assert.Equal(0, Db.Scalar<int>("SELECT COUNT(*) FROM alr.Alerts WHERE AtmId = @a AND AlertType = 'XfsManagerMissing'", ("@a", atm.AtmId)));
        Assert.Equal(100, (await ReadHealth()).Overall);

        // the XFS manager goes missing
        probe.XfsInstalled = false;
        clock.Advance(TimeSpan.FromMinutes(1));
        await monitor.SampleOnceAsync(default);
        await Ship();
        await alerts.FeedAsync(default);
        clock.Advance(TimeSpan.FromSeconds(3));
        await health.RunCycleAsync(default);
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM alr.Alerts WHERE AtmId = @a AND AlertType = 'XfsManagerMissing' AND State IN (1, 2)", ("@a", atm.AtmId)));
        var during = await ReadHealth();
        Assert.True(during.Service < 100, "service " + during.Service);
        Assert.Equal(100, during.Device);
        Assert.Equal("Degraded", during.State);
        host = await (await op.GetAsync($"/api/v1/atms/{atm.TerminalId}/host")).ReadAsync<HostDto>();
        Assert.Contains("XfsManagerMissing", host.Snapshot.ActiveConditions);

        // it is reinstalled; after the clear delay the condition clears, the alert resolves and the score recovers
        probe.XfsInstalled = true;
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await monitor.SampleOnceAsync(default);
            await Ship();
        }

        await alerts.FeedAsync(default);
        clock.Advance(TimeSpan.FromSeconds(310));   // the rule holds the alert for 300 s after the clear
        await alerts.SweepAsync(default);
        clock.Advance(TimeSpan.FromSeconds(3));
        Db.Exec("UPDATE core.Heartbeat SET LastSeenUtc = @t WHERE AtmId = @a", ("@t", clock.GetUtcNow().UtcDateTime), ("@a", atm.AtmId));
        await health.RunCycleAsync(default);
        
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM evt.HardwareEvents WHERE AtmId = @a AND EventType = 'ConditionCleared'", ("@a", atm.AtmId)));
        Assert.Equal(0, Db.Scalar<int>("SELECT COUNT(*) FROM alr.Alerts WHERE AtmId = @a AND AlertType = 'XfsManagerMissing' AND State IN (1, 2)", ("@a", atm.AtmId)));
        var after = await ReadHealth();
        Assert.Equal(("Healthy", 100), (after.State, after.Overall));
    }
}
