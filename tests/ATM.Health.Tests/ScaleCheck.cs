using System.Diagnostics;
using Atm360.Health.Engine;
using Xunit.Abstractions;

namespace Atm360.Health.Tests;

/// <summary>
/// Opt-in timing check for a 10,000 ATM fleet (set ATM360_SCALE=1 with ATM360_TEST_SQL). It creates the ATMs, scores them twice and removes them again.
/// Numbers depend on the machine, so it asserts only a generous bound and prints the measurements.
/// </summary>
[Collection("engine")]
public class ScaleCheck(ITestOutputHelper output)
{
    [SqlFact]
    public async Task A_fleet_of_ten_thousand_ATMs_is_scored_within_the_interval()
    {
        if (Environment.GetEnvironmentVariable("ATM360_SCALE") != "1")
        {
            output.WriteLine("Skipped: set ATM360_SCALE=1 to run.");
            return;
        }

        var region = Db.Unique("SC");
        Db.Exec(
            """
            ;WITH n AS (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT core.ATM (TerminalId, VendorId, Model, Region, Operational, Connectivity, OperatingSystem)
            SELECT CONCAT(@r, n.i), v.VendorId, N'Scale', @r, 1, 1, N'Windows 10 IoT Enterprise LTSC' FROM n CROSS JOIN (SELECT VendorId FROM core.ATMVendor WHERE VendorType = 1) v;
            INSERT core.ATMDevice (AtmId, DeviceClass, LogicalName) SELECT AtmId, 2, N'CashDispenser' FROM core.ATM WHERE Region = @r;
            INSERT core.ATMDevice (AtmId, DeviceClass, LogicalName) SELECT AtmId, 6, N'Sensors' FROM core.ATM WHERE Region = @r;
            INSERT core.Heartbeat (AtmId, LastSeenUtc, LastAgentSequence, BufferedEventCount, AgentUptimeSeconds, ClockOffsetMs) SELECT AtmId, SYSUTCDATETIME(), 1, 0, 86400, 0 FROM core.ATM WHERE Region = @r;
            INSERT alr.Alerts (AtmId, AlertType, Title, Severity, State, FirstSeenUtc, LastSeenUtc, CorrelationKey)
            SELECT TOP (500) AtmId, N'CashLow', N'Cash low', 3, 1, SYSUTCDATETIME(), SYSUTCDATETIME(), CONCAT('SC', AtmId) FROM core.ATM WHERE Region = @r ORDER BY AtmId;
            """, ("@r", region));
        var ids = new List<int>();
        using (var c = new Microsoft.Data.SqlClient.SqlConnection(TestDb.Admin))
        {
            c.Open();
            using var cmd = new Microsoft.Data.SqlClient.SqlCommand("SELECT AtmId FROM core.ATM WHERE Region = @r", c);
            cmd.Parameters.AddWithValue("@r", region);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                ids.Add(r.GetInt32(0));
            }
        }

        try
        {
            var rig = new Rig();
            rig.Options.PageSize = 1000;
            rig.Ids.AddRange(ids);
            var p = rig.Processor();
            var sw = Stopwatch.StartNew();
            Assert.Equal(10_000, await rig.CycleAsync(p));
            var first = sw.Elapsed;
            Db.Exec("UPDATE core.Heartbeat SET LastSeenUtc = @t WHERE AtmId IN (SELECT AtmId FROM core.ATM WHERE Region = @r)", ("@t", rig.Now.AddSeconds(30)), ("@r", region));
            sw.Restart();
            Assert.Equal(10_000, await rig.CycleAsync(p, TimeSpan.FromSeconds(30)));
            var steady = sw.Elapsed;
            output.WriteLine($"First cycle (10,000 inserts): {first.TotalSeconds:0.0} s. Steady cycle (nothing changed): {steady.TotalSeconds:0.0} s. Written in steady cycle: {rig.Status.Snapshot().RowsWritten}.");
            Assert.True(steady < TimeSpan.FromSeconds(30), $"A steady cycle took {steady.TotalSeconds:0.0} s.");
            Assert.Equal(0, rig.Status.Snapshot().RowsWritten);
        }
        finally
        {
            Db.Exec(
                """
                DELETE h FROM core.ATMHealthHistory h JOIN core.ATM a ON a.AtmId = h.AtmId WHERE a.Region = @r;
                DELETE h FROM core.ATMHealth h JOIN core.ATM a ON a.AtmId = h.AtmId WHERE a.Region = @r;
                DELETE x FROM alr.Alerts x JOIN core.ATM a ON a.AtmId = x.AtmId WHERE a.Region = @r;
                DELETE x FROM core.Heartbeat x JOIN core.ATM a ON a.AtmId = x.AtmId WHERE a.Region = @r;
                DELETE x FROM core.ATMDevice x JOIN core.ATM a ON a.AtmId = x.AtmId WHERE a.Region = @r;
                DELETE core.ATM WHERE Region = @r;
                """, ("@r", region));
        }
    }
}
