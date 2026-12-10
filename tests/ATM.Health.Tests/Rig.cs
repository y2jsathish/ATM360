using Atm360.Health;
using Atm360.Health.Engine;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Atm360.Health.Tests;

public static class TestDb
{
    public static readonly string? Admin = Environment.GetEnvironmentVariable("ATM360_TEST_SQL");

    /// <summary>The service's own login. When set it is a member of atm360_worker only, which proves the service needs nothing more.</summary>
    public static readonly string? Worker = Environment.GetEnvironmentVariable("ATM360_TEST_WORKER_SQL") ?? Admin;

    public static readonly string? Api = Environment.GetEnvironmentVariable("ATM360_TEST_APP_SQL");
}

public sealed class SqlFactAttribute : FactAttribute
{
    public SqlFactAttribute()
    {
        if (TestDb.Admin is null)
        {
            Skip = "ATM360_TEST_SQL is not set.";
        }
    }
}

public sealed class RoleFactAttribute : FactAttribute
{
    public RoleFactAttribute()
    {
        if (TestDb.Admin is null || TestDb.Api is null || Environment.GetEnvironmentVariable("ATM360_TEST_WORKER_SQL") is null)
        {
            Skip = "ATM360_TEST_SQL, ATM360_TEST_APP_SQL and ATM360_TEST_WORKER_SQL are not all set.";
        }
    }
}

public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>A store that only reads the ATMs a test created, so services running in other test projects at the same time are never touched.</summary>
public sealed class ScopedStore(string cs, IReadOnlyCollection<int> ids) : HealthStore(cs)
{
    protected override IReadOnlyCollection<int>? OnlyAtmIds => ids;
}

public static class Db
{
    public static string Unique(string p) => p + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    public static readonly string RunRegion = Unique("HT");

    public static T? Scalar<T>(string sql, params (string, object?)[] p) => ScalarOn<T>(TestDb.Admin!, sql, p);

    public static T? ScalarOn<T>(string cs, string sql, params (string, object?)[] p)
    {
        using var c = new SqlConnection(cs);
        c.Open();
        using var cmd = new SqlCommand(sql, c);
        foreach (var (n, v) in p)
        {
            cmd.Parameters.Add(v is DateTime d ? new SqlParameter(n, System.Data.SqlDbType.DateTime2) { Value = DateTime.SpecifyKind(d, DateTimeKind.Utc) } : new SqlParameter(n, v ?? DBNull.Value));
        }

        var r = cmd.ExecuteScalar();
        return r is null or DBNull ? default : (T)Convert.ChangeType(r, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }

    public static void Exec(string sql, params (string, object?)[] p) => Scalar<object>(sql, p);

    /// <summary>An ATM with a cash dispenser, a printer and a sensors unit, and (by default) a heartbeat from "now".</summary>
    public static int SeedAtm(DateTime? heartbeatUtc = null, bool heartbeat = true, string? os = "Windows 10 IoT Enterprise LTSC", bool dispenser = true, bool siu = true, bool active = true, int? buffered = 0, long? uptime = 86_400, int? offsetMs = 0)
    {
        var id = Scalar<int>(
            """
            INSERT core.ATM (TerminalId, VendorId, Model, Region, Operational, Connectivity, OperatingSystem, IsActive)
            OUTPUT INSERTED.AtmId
            SELECT @t, VendorId, N'TestModel', @r, 1, 1, @os, @act FROM core.ATMVendor WHERE VendorType = 1
            """, ("@t", Unique("T")), ("@r", RunRegion), ("@os", os), ("@act", active));
        Exec("INSERT core.ATMDevice (AtmId, DeviceClass, LogicalName) VALUES (@a, 4, N'Printer')", ("@a", id));
        if (dispenser)
        {
            Exec("INSERT core.ATMDevice (AtmId, DeviceClass, LogicalName) VALUES (@a, 2, N'CashDispenser')", ("@a", id));
        }

        if (siu)
        {
            Exec("INSERT core.ATMDevice (AtmId, DeviceClass, LogicalName) VALUES (@a, 6, N'Sensors')", ("@a", id));
        }

        if (heartbeat)
        {
            Exec("INSERT core.Heartbeat (AtmId, LastSeenUtc, LastAgentSequence, BufferedEventCount, ClockOffsetMs, AgentUptimeSeconds) VALUES (@a, @t, 1, @b, @o, @u)",
                ("@a", id), ("@t", heartbeatUtc ?? DateTime.UtcNow), ("@b", buffered), ("@o", offsetMs), ("@u", uptime));
        }

        return id;
    }

    public static long Alert(int atmId, string type, byte severity, byte state = 1, int? ruleId = null)
    {
        var id = Scalar<long>(
            """
            INSERT alr.Alerts (AtmId, AlertType, Title, Severity, State, FirstSeenUtc, LastSeenUtc, ResolvedUtc, ResolutionReason, AcknowledgedUtc, AcknowledgedBy)
            OUTPUT INSERTED.AlertId
            VALUES (@a, @t, @t, @s, @st, SYSUTCDATETIME(), SYSUTCDATETIME(), CASE WHEN @st >= 4 THEN SYSUTCDATETIME() END, CASE WHEN @st >= 4 THEN N'test' END, CASE WHEN @st = 2 THEN SYSUTCDATETIME() END, CASE WHEN @st = 2 THEN N'tester' END)
            """, ("@a", atmId), ("@t", type), ("@s", severity), ("@st", state));
        if (ruleId is { } r)
        {
            Exec("INSERT alr.AlertEngineState (AlertId, RuleId) VALUES (@i, @r)", ("@i", id), ("@r", r));
        }

        return id;
    }

    public static int RuleWithBase(string alertType, byte baseSeverity) =>
        Scalar<int>("INSERT alr.AlertRules (Name, EventType, Condition, AlertType, Title, BaseSeverity) OUTPUT INSERTED.RuleId VALUES (@n, 'ConditionRaised', @c, @t, @t, @b)", ("@n", Unique("hrule")), ("@c", Unique("c")), ("@t", alertType), ("@b", baseSeverity));

    public sealed record Stored(int? Overall, int State, int? Device, int? Cash, int? Network, int? Service, int? Os, int? Security, string? Reasons, string Algorithm, DateTime CalculatedUtc);

    public static Stored? Health(int atmId, string? cs = null)
    {
        using var c = new SqlConnection(cs ?? TestDb.Admin);
        c.Open();
        using var cmd = new SqlCommand("SELECT OverallScore, HealthState, DeviceScore, CashScore, NetworkScore, ServiceScore, OsScore, SecurityScore, ReasonsJson, AlgorithmVersion, CalculatedUtc FROM core.ATMHealth WHERE AtmId = @a", c);
        cmd.Parameters.AddWithValue("@a", atmId);
        using var r = cmd.ExecuteReader();
        if (!r.Read())
        {
            return null;
        }

        int? B(int i) => r.IsDBNull(i) ? null : r.GetByte(i);
        return new Stored(B(0), r.GetByte(1), B(2), B(3), B(4), B(5), B(6), B(7), r.IsDBNull(8) ? null : r.GetString(8), r.GetString(9), r.GetDateTime(10));
    }

    public static int HistoryCount(int atmId) => Scalar<int>("SELECT COUNT(*) FROM core.ATMHealthHistory WHERE AtmId = @a", ("@a", atmId));
}

/// <summary>One service under test: its own manual clock, a store scoped to the ATMs the test names, and options a test can adjust.</summary>
public sealed class Rig
{
    public ManualClock Clock { get; } = new(new DateTimeOffset(DateTime.UtcNow.AddTicks(-(DateTime.UtcNow.Ticks % TimeSpan.TicksPerMillisecond)), TimeSpan.Zero));

    public HealthScoringOptions Options { get; } = new() { Enabled = true, PageSize = 100 };

    public HealthStatus Status { get; } = new();

    public List<int> Ids { get; } = [];

    /// <summary>ATMs whose heartbeat the rig renews before each cycle, as a live agent would, so the manual clock does not make them silent.</summary>
    private readonly List<int> _alive = [];

    public DateTime Now => Clock.GetUtcNow().UtcDateTime;

    public HealthProcessor Processor() => new(new ScopedStore(TestDb.Worker!, Ids), Microsoft.Extensions.Options.Options.Create(Options), Clock, Status, NullLogger<HealthProcessor>.Instance);

    public int Seed(Action<List<int>>? _ = null, DateTime? heartbeatUtc = null, bool heartbeat = true, string? os = "Windows 10 IoT Enterprise LTSC", bool dispenser = true, bool siu = true, bool active = true, int? buffered = 0, long? uptime = 86_400, int? offsetMs = 0)
    {
        var id = Db.SeedAtm(heartbeatUtc ?? Now, heartbeat, os, dispenser, siu, active, buffered, uptime, offsetMs);
        Ids.Add(id);
        if (heartbeat && heartbeatUtc is null)
        {
            _alive.Add(id);
        }

        return id;
    }

    public async Task<int> CycleAsync(HealthProcessor p, TimeSpan? advance = null)
    {
        Clock.Advance(advance ?? TimeSpan.FromSeconds(1));
        foreach (var id in _alive)
        {
            Db.Exec("UPDATE core.Heartbeat SET LastSeenUtc = @t WHERE AtmId = @a", ("@t", Now), ("@a", id));
        }

        return await p.RunCycleAsync(default);
    }
}
