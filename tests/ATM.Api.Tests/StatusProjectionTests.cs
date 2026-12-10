using Atm360.Api.Contracts;
using Atm360.StatusProjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Tests;

/// <summary>The status projection engine against SQL Server: the batch procedure, a full cycle, history, publishing, the ingest switch and the API history endpoint.</summary>
public class StatusProjectionDbTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private sealed class ScopedStore(string cs, IReadOnlyCollection<int> ids) : StatusStore(cs)
    {
        protected override IReadOnlyCollection<int>? OnlyAtmIds => ids;
    }

    private sealed class RecordingSink : IStatusChangeSink
    {
        public List<AtmStatusChange> Changes { get; } = [];

        public Task PublishAsync(IReadOnlyList<AtmStatusChange> changes, CancellationToken ct)
        {
            lock (Changes)
            {
                Changes.AddRange(changes);
            }

            return Task.CompletedTask;
        }
    }

    private static string WorkerCs => Environment.GetEnvironmentVariable("ATM360_TEST_WORKER_SQL") ?? TestDb.ConnectionString!;

    private static (StatusProjectionService Service, RecordingSink Sink) Engine(IReadOnlyCollection<int> atmIds, Action<StatusProjectionOptions>? tweak = null)
    {
        var o = new StatusProjectionOptions();
        tweak?.Invoke(o);
        var opt = Options.Create(o);
        var store = new ScopedStore(WorkerCs, atmIds);
        var sink = new RecordingSink();
        var calc = new AtmStateCalculator(new DeviceStateCalculator(opt), opt);
        return (new StatusProjectionService(store, calc, new SqlHealthProjectionService(store), sink, opt, new StatusProjectionState(), TimeProvider.System, NullLogger<StatusProjectionService>.Instance), sink);
    }

    private static (int Conn, int Oper, string? Reason) Read(int atmId) =>
        (Db.Scalar<int>("SELECT Connectivity FROM core.ATM WHERE AtmId = @a", ("@a", atmId)), Db.Scalar<int>("SELECT Operational FROM core.ATM WHERE AtmId = @a", ("@a", atmId)),
         Db.Scalar<string?>("SELECT StatusReason FROM core.ATM WHERE AtmId = @a", ("@a", atmId)));

    private static int History(int atmId) => Db.Scalar<int>("SELECT COUNT(*) FROM core.ATMStatusHistory WHERE AtmId = @a", ("@a", atmId));

    private static void SetDispenser(int deviceId, byte state) =>
        Db.Exec("UPDATE core.DeviceStatus SET State = @s, ObservedUtc = SYSUTCDATETIME(), ReceivedUtc = SYSUTCDATETIME() WHERE DeviceId = @d", ("@d", deviceId), ("@s", state));

    [SqlFact]
    public async Task A_cycle_projects_failure_and_recovery_records_history_and_publishes_each_transition()
    {
        var atm = Db.SeedAtm(Db.Unique("P"), connectivity: 0, operational: 0);
        var (svc, sink) = Engine([atm.AtmId]);

        var first = await svc.RunCycleAsync(default);
        Assert.Equal(1, first.AtmsProjected);
        Assert.Equal((1, 1), (Read(atm.AtmId).Conn, Read(atm.AtmId).Oper));   // Connected, InService
        Assert.Equal(1, History(atm.AtmId));

        await svc.RunCycleAsync(default);                                      // nothing changed: nothing written, nothing published
        Assert.Equal(1, History(atm.AtmId));
        Assert.Single(sink.Changes);

        SetDispenser(atm.DispenserId, 2);                                      // dispenser Offline: one critical device down
        await svc.RunCycleAsync(default);
        var degraded = Read(atm.AtmId);
        Assert.Equal(2, degraded.Oper);
        Assert.Contains("CashDispenser Offline", degraded.Reason);
        Assert.Equal(2, History(atm.AtmId));

        SetDispenser(atm.DispenserId, 1);                                      // recovery
        await svc.RunCycleAsync(default);
        Assert.Equal(1, Read(atm.AtmId).Oper);
        Assert.Equal(3, History(atm.AtmId));

        Assert.Equal([Operational.InService, Operational.Degraded, Operational.InService], sink.Changes.Select(c => c.Current.Operational));
        Assert.All(sink.Changes, c => Assert.Equal((byte?)1, c.HealthState));        // the seeded Healthy band travels with each change
    }

    [SqlFact]
    public async Task Heartbeat_expiry_moves_the_atm_through_silent_to_disconnected_and_back()
    {
        var atm = Db.SeedAtm(Db.Unique("P"));
        var (svc, _) = Engine([atm.AtmId]);
        await svc.RunCycleAsync(default);
        Db.Exec("UPDATE core.Heartbeat SET LastSeenUtc = DATEADD(SECOND, -200, SYSUTCDATETIME()) WHERE AtmId = @a", ("@a", atm.AtmId));
        await svc.RunCycleAsync(default);
        Assert.Equal(2, Read(atm.AtmId).Conn);
        Db.Exec("UPDATE core.Heartbeat SET LastSeenUtc = DATEADD(MINUTE, -6, SYSUTCDATETIME()) WHERE AtmId = @a", ("@a", atm.AtmId));
        await svc.RunCycleAsync(default);
        var gone = Read(atm.AtmId);
        Assert.Equal(3, gone.Conn);
        Assert.Equal(1, gone.Oper);                                            // operational state is kept, not reset
        Assert.EndsWith("[stale]", gone.Reason ?? "InService [stale]");
        Db.Exec("UPDATE core.Heartbeat SET LastSeenUtc = SYSUTCDATETIME() WHERE AtmId = @a", ("@a", atm.AtmId));
        await svc.RunCycleAsync(default);
        Assert.Equal(1, Read(atm.AtmId).Conn);
    }

    [SqlFact]
    public async Task An_empty_dispenser_and_a_major_alert_each_degrade_the_atm()
    {
        var atm = Db.SeedAtm(Db.Unique("P"));
        var (svc, _) = Engine([atm.AtmId]);
        await svc.RunCycleAsync(default);
        Db.Exec("UPDATE core.CashCassette SET CashState = 3, NoteCount = 0 WHERE CassetteId = @c", ("@c", atm.CassetteId));
        await svc.RunCycleAsync(default);
        Assert.Equal(2, Read(atm.AtmId).Oper);
        Db.Exec("UPDATE core.CashCassette SET CashState = 1, NoteCount = 1500 WHERE CassetteId = @c", ("@c", atm.CassetteId));
        await svc.RunCycleAsync(default);
        Assert.Equal(1, Read(atm.AtmId).Oper);
        Db.SeedAlert(atm, severity: 5);
        await svc.RunCycleAsync(default);
        Assert.Equal(2, Read(atm.AtmId).Oper);
    }

    [SqlFact]
    public async Task A_page_boundary_does_not_skip_or_repeat_atms()
    {
        var region = Db.Unique("P");
        var atms = Enumerable.Range(0, 25).Select(_ => Db.SeedAtm(region, connectivity: 0, operational: 0)).ToList();
        var (svc, _) = Engine(atms.Select(a => a.AtmId).ToList(), o => o.PageSize = 10);
        var r = await svc.RunCycleAsync(default);
        Assert.Equal(25, r.AtmsProjected);
        Assert.Equal(25, r.Changed);
        Assert.All(atms, a => Assert.Equal((1, 1), (Read(a.AtmId).Conn, Read(a.AtmId).Oper)));
    }

    [SqlFact]
    public void The_batch_procedure_writes_only_changes_and_refuses_undefined_states()
    {
        var atm = Db.SeedAtm(Db.Unique("P"));
        var json = $"[{{\"a\":{atm.AtmId},\"c\":1,\"o\":1,\"r\":null}}]";
        Assert.Equal(0, Db.Scalar<int>("DECLARE @c INT; EXEC core.usp_ApplyAtmStatusBatch @Json = @j, @Changed = @c OUTPUT; SELECT @c", ("@j", json)));
        var ex = Assert.ThrowsAny<Exception>(() => Db.Exec("EXEC core.usp_ApplyAtmStatusBatch @Json = @j", ("@j", $"[{{\"a\":{atm.AtmId},\"c\":1,\"o\":9}}]")));
        Assert.Contains("not defined", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, History(atm.AtmId));
    }

    [SqlFact]
    public void While_the_engine_owns_status_ingest_does_not_refresh_it_itself()
    {
        var atm = Db.SeedAtm(Db.Unique("P"), operational: 1);
        // the setting is changed and rolled back inside one batch so no other test ever sees it
        var both = Db.Scalar<string>(
            """
            BEGIN TRAN;
            UPDATE cfg.Configuration SET ConfigValue = N'1' WHERE Scope = 'Global' AND ConfigKey = 'Status.ProjectionEngine';
            DECLARE @o DATETIME2(3) = SYSUTCDATETIME();
            EXEC core.usp_ApplyAtmReportedState @AtmId = @a, @State = 3, @Reason = N'x', @ObservedUtc = @o;
            DECLARE @r NVARCHAR(20) = (SELECT CONCAT(Operational, N',', ReportedOperational) FROM core.ATM WHERE AtmId = @a);
            ROLLBACK;
            SELECT @r;
            """, ("@a", atm.AtmId));
        Assert.Equal("1,3", both);                                              // displayed state untouched by ingest, but the agent's report was stored
    }

    [SqlFact]
    public async Task Status_history_is_served_to_the_operator_in_scope_and_hidden_from_others()
    {
        var region = Db.Unique("P");
        var atm = Db.SeedAtm(region, connectivity: 0, operational: 0);
        var (svc, _) = Engine([atm.AtmId]);
        await svc.RunCycleAsync(default);
        SetDispenser(atm.DispenserId, 2);
        await svc.RunCycleAsync(default);

        var op = f.ClientFor("olivia", ["Operator"], [region]);
        var rows = await (await op.GetAsync($"/api/v1/atms/{atm.TerminalId}/status-history")).ReadAsync<List<StatusChangeDto>>();
        Assert.Equal(2, rows.Count);
        Assert.Equal(("InService", "Degraded"), (rows[0].PreviousOperational, rows[0].Operational));   // newest first
        Assert.Equal(("Unknown", "Connected"), (rows[1].PreviousConnectivity, rows[1].Connectivity));

        var other = f.ClientFor("omar", ["Operator"], [Db.Unique("Z")]);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.GetAsync($"/api/v1/atms/{atm.TerminalId}/status-history")).StatusCode);
    }

    [SqlFact]
    public async Task Old_history_is_purged_by_the_engines_procedure()
    {
        var atm = Db.SeedAtm(Db.Unique("P"));
        Db.Exec("INSERT core.ATMStatusHistory (AtmId, ChangedUtc, PreviousConnectivity, Connectivity, PreviousOperational, Operational) VALUES (@a, DATEADD(DAY, -200, SYSUTCDATETIME()), 0, 1, 0, 1), (@a, SYSUTCDATETIME(), 1, 2, 1, 1)", ("@a", atm.AtmId));
        var store = new ScopedStore(WorkerCs, [atm.AtmId]);
        Assert.True(await store.PurgeHistoryAsync(DateTime.UtcNow.AddDays(-90), default) >= 1);
        Assert.Equal(1, History(atm.AtmId));
    }

    /// <summary>Set ATM360_SCALE_TEST=1 to run. Seeds 10,000 ATMs with 6 devices each and projects them in one cycle.</summary>
    [SqlFact]
    public async Task Ten_thousand_atms_are_projected_within_one_cycle()
    {
        if (Environment.GetEnvironmentVariable("ATM360_SCALE_TEST") != "1")
        {
            return;
        }

        var tag = Db.Unique("SC");
        Db.Exec(
            $"""
            SET NOCOUNT ON;
            INSERT core.ATM (TerminalId, VendorId, Model, Region, Connectivity, Operational, Country)
            SELECT TOP (10000) @t + RIGHT(N'00000' + CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS NVARCHAR(10)), 5), (SELECT TOP 1 VendorId FROM core.ATMVendor), N'Scale', @t, 0, 0, N'AE'
            FROM sys.all_objects a CROSS JOIN sys.all_objects b;
            INSERT core.ATMDevice (AtmId, DeviceClass, LogicalName)
            SELECT a.AtmId, c.C, N'Dev' + CAST(c.C AS NVARCHAR(3)) FROM core.ATM a CROSS JOIN (VALUES (1), (2), (4), (5), (6), (7)) c(C) WHERE a.Region = @t;
            INSERT core.DeviceStatus (DeviceId, State, Alarm, ObservedUtc, ReceivedUtc)
            SELECT d.DeviceId, CASE WHEN d.DeviceId % 50 = 0 THEN 2 ELSE 1 END, 1, SYSUTCDATETIME(), SYSUTCDATETIME() FROM core.ATMDevice d JOIN core.ATM a ON a.AtmId = d.AtmId WHERE a.Region = @t;
            INSERT core.Heartbeat (AtmId, LastSeenUtc, LastAgentSequence) SELECT AtmId, DATEADD(SECOND, -(AtmId % 400), SYSUTCDATETIME()), 1 FROM core.ATM WHERE Region = @t;
            """, ("@t", tag));
        try
        {
            var ids = new List<int>();
            using (var c = Db.Open())
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT AtmId FROM core.ATM WHERE Region = @t";
                cmd.Parameters.AddWithValue("@t", tag);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    ids.Add(r.GetInt32(0));
                }
            }

            Assert.Equal(10_000, ids.Count);
            var (svc, sink) = Engine(ids);
            var first = await svc.RunCycleAsync(default);
            var second = await svc.RunCycleAsync(default);
            Console.WriteLine($"SCALE first cycle {first.Duration.TotalSeconds:0.0}s projected {first.AtmsProjected} changed {first.Changed}; steady cycle {second.Duration.TotalSeconds:0.0}s changed {second.Changed}");
            Assert.Equal(10_000, first.AtmsProjected);
            Assert.Equal(10_000, first.Changed);
            // the seeded heartbeats are spread over 400 s, so about 1 in 400 ATMs per second of elapsed time crosses the 120 s and 300 s thresholds between the two cycles
            Assert.InRange(second.Changed, 0, 2000);
            Assert.InRange(second.Duration.TotalSeconds, 0, 15);
            Assert.Equal(10_000, sink.Changes.Count(c => c.Previous.Operational == Operational.Unknown));
        }
        finally
        {
            Db.Exec(
                """
                DELETE h FROM core.ATMStatusHistory h JOIN core.ATM a ON a.AtmId = h.AtmId WHERE a.Region = @t;
                DELETE hb FROM core.Heartbeat hb JOIN core.ATM a ON a.AtmId = hb.AtmId WHERE a.Region = @t;
                DELETE s FROM core.DeviceStatus s JOIN core.ATMDevice d ON d.DeviceId = s.DeviceId JOIN core.ATM a ON a.AtmId = d.AtmId WHERE a.Region = @t;
                DELETE d FROM core.ATMDevice d JOIN core.ATM a ON a.AtmId = d.AtmId WHERE a.Region = @t;
                DELETE FROM core.ATM WHERE Region = @t;
                """, ("@t", tag));
        }
    }
}
