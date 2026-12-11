using SimProvisioning = Atm360.XfsSimulator.Provisioning;
using System.Text.Json;
using Atm360.Api.Contracts;
using Atm360.Devices;
using Atm360.Monitoring;
using Atm360.XfsSimulator;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace Atm360.Api.Tests;

/// <summary>The simulated fleet reporting to the real API and database. Everything the simulator expects is compared with what the server stored.</summary>
public class SimulatorIntegrationTests(ApiFactory f, ITestOutputHelper output) : IClassFixture<ApiFactory>
{
    private static string NewPrefix() => "Z" + Guid.NewGuid().ToString("N")[..5].ToUpperInvariant();

    private sealed record Stored(string Terminal, string Device, IReadOnlySet<string> Conditions);

    private static List<Stored> ReadConditions(string prefix)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT a.TerminalId, d.LogicalName, ds.DetailJson
            FROM core.ATM a JOIN core.ATMDevice d ON d.AtmId = a.AtmId LEFT JOIN core.DeviceStatus ds ON ds.DeviceId = d.DeviceId
            WHERE a.TerminalId LIKE @p + N'%'
            """;
        cmd.Parameters.AddWithValue("@p", prefix);
        var list = new List<Stored>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var conditions = new HashSet<string>(StringComparer.Ordinal);
            if (!r.IsDBNull(2))
            {
                using var doc = JsonDocument.Parse(r.GetString(2));
                foreach (var x in doc.RootElement.GetProperty("conditions").EnumerateArray())
                {
                    conditions.Add(x.GetString()!);
                }
            }

            list.Add(new Stored(r.GetString(0), r.GetString(1), conditions));
        }

        return list;
    }

    private static Dictionary<string, byte?> ReadReported(string prefix)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT TerminalId, ReportedOperational FROM core.ATM WHERE TerminalId LIKE @p + N'%'";
        cmd.Parameters.AddWithValue("@p", prefix);
        using var r = cmd.ExecuteReader();
        var d = new Dictionary<string, byte?>(StringComparer.Ordinal);
        while (r.Read())
        {
            d[r.GetString(0)] = r.IsDBNull(1) ? null : r.GetByte(1);
        }

        return d;
    }

    /// <summary>Compares every simulated ATM with the database. Returns the differences (empty means the server holds exactly what the simulator expects).</summary>
    private static List<string> Compare(IReadOnlyList<SimAtm> fleet, string prefix)
    {
        var diffs = new List<string>();
        var stored = ReadConditions(prefix).ToDictionary(s => (s.Terminal, s.Device));
        var reported = ReadReported(prefix);
        foreach (var atm in fleet)
        {
            foreach (var (device, expected) in atm.ExpectedConditions())
            {
                var have = stored.TryGetValue((atm.TerminalId, device), out var s) ? s.Conditions : new HashSet<string>();
                if (!have.SetEquals(expected))
                {
                    diffs.Add($"{atm.TerminalId}/{device}: server [{string.Join(",", have.Order())}] simulator [{string.Join(",", expected)}]");
                }
            }

            var rep = reported.GetValueOrDefault(atm.TerminalId);
            if (rep is null ? atm.Operational != OperationalState.InService : rep != (byte)atm.Operational)
            {
                diffs.Add($"{atm.TerminalId}: server reported state {rep?.ToString() ?? "none"}, simulator {atm.Operational}");
            }
        }

        return diffs;
    }

    private static void Cleanup(string prefix)
    {
        try
        {
            Db.Exec(SimProvisioning.Cleanup(prefix));
        }
        catch (SqlException ex)
        {
            throw new InvalidOperationException("Provisioning.Cleanup did not run cleanly: " + ex.Message, ex);
        }
    }

    [SqlFact]
    public async Task One_scenario_after_another_leaves_the_server_holding_exactly_what_the_simulator_expects()
    {
        var prefix = NewPrefix();
        // Scenarios share one clock and run back to back, about 31 minutes each: start early enough that the last event is not in the future (the server quarantines those).
        var clock = new ManualClock(DateTimeOffset.UtcNow.AddHours(-12));
        var fleet = FleetGenerator.Generate(new FleetSpec { Count = 20, Prefix = prefix, Seed = 11 }, clock);
        Db.Exec(SimProvisioning.Script(fleet));
        try
        {
            var metrics = new RunMetrics();
            var transport = new HttpIngestTransport(f.AgentClient);
            var names = Scenarios.BuiltIn.Select(s => s.Name).ToList();
            for (var i = 0; i < fleet.Count; i++)
            {
                var sc = Scenarios.Find(names[i % names.Count]);
                var atm = fleet[i];
                var report = await ScenarioRunner.RunAsync(atm, sc, clock, a => AtmPump.PumpAsync(a, transport, metrics));
                Assert.True(report.Passed, report.Scenario + ": " + string.Join("; ", report.Checkpoints.Where(c => !c.Passed).Select(c => c.Detail)));
                clock.Advance(TimeSpan.FromSeconds(1));
            }

            foreach (var a in fleet)
            {
                await AtmPump.PumpAsync(a, transport, metrics);
            }

            var m = metrics.Snapshot();
            Assert.Equal(0, m.EventBatchFailures);
            Assert.Equal(m.EventsSent, m.EventsAccepted);
            Assert.Equal(0, m.Quarantined);
            Assert.Empty(Compare(fleet, prefix));
        }
        finally
        {
            Cleanup(prefix);
        }
    }

    [SqlFact]
    public async Task A_replayed_batch_is_counted_as_duplicates_and_changes_nothing()
    {
        var prefix = NewPrefix();
        var clock = new ManualClock(DateTimeOffset.UtcNow.AddMinutes(-30));
        var fleet = FleetGenerator.Generate(new FleetSpec { Count = 1, Prefix = prefix }, clock);
        Db.Exec(SimProvisioning.Script(fleet));
        try
        {
            var atm = fleet[0];
            atm.Inject(SimFault.CashEmpty);
            clock.Advance(TimeSpan.FromMinutes(1));
            atm.Inject(SimFault.PrinterJam);
            var batch = atm.TakeBatch(100, out _);
            var transport = new HttpIngestTransport(f.AgentClient);
            var first = await transport.SendEventsAsync(atm.TerminalId, batch, default);
            var again = await transport.SendEventsAsync(atm.TerminalId, batch, default);
            Assert.Equal(batch.Count, first!.Accepted);
            Assert.Equal(batch.Count, again!.Duplicates);
            Assert.Equal(0, again.Accepted);
            atm.Acknowledge(batch.Count);
            Assert.Empty(Compare(fleet, prefix));
        }
        finally
        {
            Cleanup(prefix);
        }
    }

    [SqlFact]
    public async Task The_100_atm_lab_with_random_faults_matches_the_database_exactly()
    {
        var prefix = NewPrefix();
        var clock = new ManualClock(DateTimeOffset.UtcNow.AddHours(-1));
        var fleet = FleetGenerator.Generate(new FleetSpec { Count = 100, Prefix = prefix, Seed = 2026 }, clock);
        Db.Exec(SimProvisioning.Script(fleet));
        try
        {
            var metrics = new RunMetrics();
            var transport = new HttpIngestTransport(f.AgentClient);
            await FleetRunner.RunAsync(fleet, transport, metrics, new FleetRunOptions(TimeSpan.FromMinutes(1), 20, Parallelism: 8, Chaos: new ChaosOptions(6, 3, 77)), clock);
            foreach (var a in fleet)
            {
                await AtmPump.PumpAsync(a, transport, metrics, cash: true);
            }

            var m = metrics.Snapshot();
            output.WriteLine($"100 ATMs: sent {m.EventsSent}, accepted {m.EventsAccepted}, heartbeats {m.Heartbeats}, p50 {m.P50Ms:F0} ms, p95 {m.P95Ms:F0} ms, max {m.MaxMs:F0} ms");
            Assert.True(m.EventsSent > 50, "the chaos run produced almost no events");
            Assert.Equal(0, m.EventBatchFailures);
            Assert.Equal(0, m.HeartbeatFailures);
            Assert.Equal(m.EventsSent, m.EventsAccepted);
            Assert.Equal(0, m.Quarantined);
            Assert.Empty(Compare(fleet, prefix));
            Assert.Equal(fleet.Count, Db.Scalar<int>("SELECT COUNT(*) FROM core.Heartbeat h JOIN core.ATM a ON a.AtmId = h.AtmId WHERE a.TerminalId LIKE @p + N'%'", ("@p", prefix)));
        }
        finally
        {
            Cleanup(prefix);
        }
    }

    [SqlFact]
    public async Task An_atm_that_goes_dark_stops_sending_heartbeats_and_its_buffered_events_arrive_in_order_afterwards()
    {
        var prefix = NewPrefix();
        var clock = new ManualClock(DateTimeOffset.UtcNow.AddMinutes(-40));
        var fleet = FleetGenerator.Generate(new FleetSpec { Count = 1, Prefix = prefix }, clock);
        Db.Exec(SimProvisioning.Script(fleet));
        try
        {
            var atm = fleet[0];
            var metrics = new RunMetrics();
            var transport = new HttpIngestTransport(f.AgentClient);
            await AtmPump.PumpAsync(atm, transport, metrics);
            var beats = metrics.Snapshot().Heartbeats;
            atm.Inject(SimFault.NetworkFailure);
            clock.Advance(TimeSpan.FromMinutes(1));
            atm.Inject(SimFault.CashLow);
            clock.Advance(TimeSpan.FromMinutes(1));
            atm.Inject(SimFault.CashEmpty);
            await AtmPump.PumpAsync(atm, transport, metrics);
            Assert.Equal(beats, metrics.Snapshot().Heartbeats);
            Assert.True(atm.PendingCount >= 2);
            clock.Advance(TimeSpan.FromMinutes(10));
            atm.Clear(SimFault.NetworkFailure);
            await AtmPump.PumpAsync(atm, transport, metrics);
            Assert.Equal(0, atm.PendingCount);
            Assert.Empty(Compare(fleet, prefix));
        }
        finally
        {
            Cleanup(prefix);
        }
    }

    [SqlFact]
    public async Task The_simulated_cash_reports_are_accepted_by_the_server()
    {
        var prefix = NewPrefix();
        var clock = new ManualClock(DateTimeOffset.UtcNow.AddMinutes(-5));
        var fleet = FleetGenerator.Generate(new FleetSpec { Count = 3, Prefix = prefix, UnmonitoredDevicesShare = 0 }, clock);
        Db.Exec(SimProvisioning.Script(fleet));
        try
        {
            var transport = new HttpIngestTransport(f.AgentClient);
            foreach (var a in fleet)
            {
                a.Dispense(100);
                Assert.True(await transport.SendCashAsync(a.CashReport()!, default));
            }

            var cassettes = Db.Scalar<int>("SELECT COUNT(*) FROM core.CashCassette c JOIN core.ATMDevice d ON d.DeviceId = c.DeviceId JOIN core.ATM a ON a.AtmId = d.AtmId WHERE a.TerminalId LIKE @p + N'%'", ("@p", prefix));
            Assert.True(cassettes >= fleet.Count * 3, $"only {cassettes} cassettes stored");
        }
        finally
        {
            Cleanup(prefix);
        }
    }

    /// <summary>Stress: 1,000 ATMs through the real API and SQL Server. Set ATM360_SCALE_TEST=1 to run it.</summary>
    [SqlFact]
    public async Task The_1000_atm_stress_run_loses_nothing()
    {
        if (Environment.GetEnvironmentVariable("ATM360_SCALE_TEST") != "1")
        {
            return;
        }

        var prefix = NewPrefix();
        var clock = new ManualClock(DateTimeOffset.UtcNow.AddHours(-2));
        var fleet = FleetGenerator.Generate(new FleetSpec { Count = 1000, Prefix = prefix, Seed = 1000 }, clock);
        Db.Exec(SimProvisioning.Script(fleet));
        try
        {
            var metrics = new RunMetrics();
            var transport = new HttpIngestTransport(f.AgentClient);
            await FleetRunner.RunAsync(fleet, transport, metrics, new FleetRunOptions(TimeSpan.FromMinutes(1), 10, Parallelism: 32, Chaos: new ChaosOptions(12, 3, 1)), clock);
            foreach (var a in fleet)
            {
                await AtmPump.PumpAsync(a, transport, metrics, cash: true);
            }

            var m = metrics.Snapshot();
            output.WriteLine($"1000 ATMs: sent {m.EventsSent}, accepted {m.EventsAccepted}, heartbeats {m.Heartbeats} (failed {m.HeartbeatFailures}), {m.EventsPerSecond:F0} events/s, latency p50 {m.P50Ms:F0} p95 {m.P95Ms:F0} p99 {m.P99Ms:F0} max {m.MaxMs:F0} ms, {m.Seconds:F1} s");
            Console.WriteLine($"SCALE1000 sent={m.EventsSent} accepted={m.EventsAccepted} heartbeats={m.Heartbeats} hbFail={m.HeartbeatFailures} batchFail={m.EventBatchFailures} eps={m.EventsPerSecond:F0} p50={m.P50Ms:F0} p95={m.P95Ms:F0} p99={m.P99Ms:F0} max={m.MaxMs:F0} secs={m.Seconds:F1}");
            Assert.Equal(0, m.EventBatchFailures);
            Assert.Equal(0, m.HeartbeatFailures);
            Assert.Equal(m.EventsSent, m.EventsAccepted);
            Assert.Empty(Compare(fleet, prefix));
        }
        finally
        {
            Cleanup(prefix);
        }
    }
}
