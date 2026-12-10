using System.Text.Json;
using Atm360.Alerting;
using Atm360.Alerting.Engine;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Atm360.Alerting.Tests;

public static class TestDb
{
    /// <summary>A privileged login, used only to create and inspect test data.</summary>
    public static readonly string? Admin = Environment.GetEnvironmentVariable("ATM360_TEST_SQL");

    /// <summary>The engine's own login. When set it is a member of atm360_worker only, which proves the engine needs nothing more.</summary>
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

[CollectionDefinition("engine", DisableParallelization = true)]
public sealed class EngineCollection;

public static class Db
{
    private static long _seq = DateTime.UtcNow.Ticks;

    public static string Unique(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    /// <summary>
    /// Every ATM and channel these tests create sits in this region. Channels only match ATMs of their region, so an engine run by a test in
    /// another project at the same time never routes its alerts to this project's channels.
    /// </summary>
    public static readonly string RunRegion = Unique("RT");

    /// <summary>Removes this run's channels, escalation steps and their queued notifications. Other regions' data is left alone.</summary>
    public static void CleanChannels() => Exec(
        @"DELETE o FROM alr.NotificationOutbox o JOIN alr.NotificationChannels c ON c.ChannelId = o.ChannelId WHERE c.Region = @r;
          DELETE s FROM alr.EscalationSteps s JOIN alr.NotificationChannels c ON c.ChannelId = s.ChannelId WHERE c.Region = @r;
          DELETE alr.NotificationChannels WHERE Region = @r;", ("@r", RunRegion));

    public static SqlConnection Open(string? cs = null)
    {
        var c = new SqlConnection(cs ?? TestDb.Admin);
        c.Open();
        return c;
    }

    public static T? Scalar<T>(string sql, params (string, object?)[] p) => ScalarOn<T>(TestDb.Admin!, sql, p);

    public static T? ScalarOn<T>(string cs, string sql, params (string, object?)[] p)
    {
        using var c = Open(cs);
        using var cmd = new SqlCommand(sql, c);
        foreach (var (n, v) in p)
        {
            cmd.Parameters.Add(v is DateTime d ? new SqlParameter(n, System.Data.SqlDbType.DateTime2) { Value = DateTime.SpecifyKind(d, DateTimeKind.Utc) } : new SqlParameter(n, v ?? DBNull.Value));
        }

        var r = cmd.ExecuteScalar();
        return r is null or DBNull ? default : (T)Convert.ChangeType(r, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }

    public static void Exec(string sql, params (string, object?)[] p) => Scalar<object>(sql, p);

    public sealed record Atm(int AtmId, string TerminalId, string Region, int DeviceA, int DeviceB);

    /// <summary>ATMs created by this test process. Engines in tests only act on these, so tests running at the same time (in this or another project) cannot touch each other's data.</summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> Mine = new();

    public static Atm SeedAtm(string? region = null, byte criticality = 0, DateTime? maintenanceStart = null, DateTime? maintenanceEnd = null, bool heartbeat = true)
    {
        region ??= RunRegion;
        var terminal = Unique("T");
        var atmId = Scalar<int>(
            """
            INSERT core.ATM (TerminalId, VendorId, Model, Branch, City, Region, Operational, Connectivity, Country, SiteCriticality, MaintenanceStartUtc, MaintenanceEndUtc, MaintenanceReason)
            OUTPUT INSERTED.AtmId
            SELECT @t, VendorId, N'TestModel', N'Branch ' + @t, N'Dubai', @r, 1, 1, N'AE', @c, @ms, @me, CASE WHEN @ms IS NULL THEN NULL ELSE N'test' END FROM core.ATMVendor WHERE VendorType = 1
            """, ("@t", terminal), ("@r", region), ("@c", criticality), ("@ms", maintenanceStart), ("@me", maintenanceEnd));
        var a = Scalar<int>("INSERT core.ATMDevice (AtmId, DeviceClass, LogicalName, Manufacturer, Model) OUTPUT INSERTED.DeviceId VALUES (@a, 2, N'CashDispenser', N'Acme', N'D1')", ("@a", atmId));
        var b = Scalar<int>("INSERT core.ATMDevice (AtmId, DeviceClass, LogicalName, Manufacturer, Model) OUTPUT INSERTED.DeviceId VALUES (@a, 4, N'Printer', N'Acme', N'P1')", ("@a", atmId));
        if (heartbeat)
        {
            Exec("INSERT core.Heartbeat (AtmId, LastSeenUtc, LastAgentSequence, BufferedEventCount) VALUES (@a, SYSUTCDATETIME(), 5, 0)", ("@a", atmId));
        }

        Mine[atmId] = true;
        return new Atm(atmId, terminal, region, a, b);
    }

    public static int Rule(string condition, string alertType, Action<Dictionary<string, object?>>? tweak = null, string eventType = "ConditionRaised", string? clearType = "ConditionCleared")
    {
        var v = new Dictionary<string, object?>
        {
            ["Name"] = Unique("rule"), ["EventType"] = eventType, ["Condition"] = condition, ["AlertType"] = alertType, ["Title"] = "Test " + alertType,
            ["ClearEventType"] = clearType, ["ResolveHoldSeconds"] = 60, ["FlapWindowMinutes"] = 30, ["FlapThreshold"] = 3,
        };
        tweak?.Invoke(v);
        var cols = string.Join(',', v.Keys);
        var pars = string.Join(',', v.Keys.Select(k => "@" + k));
        return Scalar<int>($"INSERT alr.AlertRules ({cols}) OUTPUT INSERTED.RuleId VALUES ({pars})", [.. v.Select(kv => ("@" + kv.Key, kv.Value))]);
    }

    public static int Channel(string type = "Email", byte minSeverity = 4, string? region = null, string target = "ops@example.com", string? secret = null, bool resolve = true, bool raise = true) =>
        Scalar<int>(
            "INSERT alr.NotificationChannels (Name, ChannelType, Target, SecretName, MinSeverity, Region, NotifyOnRaise, NotifyOnResolve) OUTPUT INSERTED.ChannelId VALUES (@n, @t, @tg, @s, @m, @r, @raise, @res)",
            ("@n", Unique("ch")), ("@t", type), ("@tg", type == "Webhook" && target == "ops@example.com" ? "https://siem.example.com/atm360" : target), ("@s", secret), ("@m", minSeverity), ("@r", region ?? RunRegion), ("@raise", raise), ("@res", resolve));

    public static void Step(byte minSeverity, byte level, int afterMinutes, int channelId) =>
        Exec("INSERT alr.EscalationSteps (MinSeverity, [Level], AfterMinutes, ChannelId) VALUES (@s, @l, @a, @c)", ("@s", minSeverity), ("@l", level), ("@a", afterMinutes), ("@c", channelId));

    /// <summary>Stores an event as the ingest API would. ReceivedUtc is set by the caller so the test controls what the engine sees as settled.</summary>
    public static Guid Event(Atm atm, int? deviceId, string type, string? condition, byte severity, DateTime occurredUtc, DateTime receivedUtc, bool replayed = false)
    {
        var id = Guid.NewGuid();
        var attrs = condition is null ? null : JsonSerializer.Serialize(new Dictionary<string, string> { ["condition"] = condition, ["detail"] = "test detail" });
        Exec(
            """
            INSERT evt.HardwareEvents (OccurredUtc, AtmId, AgentSequence, EventId, DeviceId, VendorType, EventClass, EventType, Severity, DeviceState, DeviceTimeUtc, ReceivedUtc, Replayed, Attributes)
            VALUES (@o, @a, @seq, @id, @d, 1, 5, @type, @sev, NULL, @o, @r, @rp, @attrs)
            """, ("@o", occurredUtc), ("@a", atm.AtmId), ("@seq", Interlocked.Increment(ref _seq)), ("@id", id), ("@d", deviceId), ("@type", type), ("@sev", severity), ("@r", receivedUtc), ("@rp", replayed), ("@attrs", attrs));
        return id;
    }

    public sealed record AlertRow(long AlertId, byte State, byte Severity, int Occurrences, string? Key, DateTime? Resolved, string? Reason, int? DeviceId);

    public static List<AlertRow> Alerts(Atm atm, string? alertType = null)
    {
        using var c = Open();
        using var cmd = new SqlCommand("SELECT AlertId, State, Severity, OccurrenceCount, CorrelationKey, ResolvedUtc, ResolutionReason, DeviceId FROM alr.Alerts WHERE AtmId = @a AND (@t IS NULL OR AlertType = @t) ORDER BY AlertId", c);
        cmd.Parameters.AddWithValue("@a", atm.AtmId);
        cmd.Parameters.AddWithValue("@t", (object?)alertType ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        var list = new List<AlertRow>();
        while (r.Read())
        {
            list.Add(new AlertRow(r.GetInt64(0), r.GetByte(1), r.GetByte(2), r.GetInt32(3), r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetDateTime(5), r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetInt32(7)));
        }

        return list;
    }

    public static AlertRow Only(Atm atm, string alertType) => Assert.Single(Alerts(atm, alertType));

    public static List<(byte Action, byte? From, byte To, string Actor, string? Notes)> History(long alertId)
    {
        using var c = Open();
        using var cmd = new SqlCommand("SELECT Action, FromState, ToState, Actor, Notes FROM alr.AlertHistory WHERE AlertId = @a ORDER BY HistoryId", c);
        cmd.Parameters.AddWithValue("@a", alertId);
        using var r = cmd.ExecuteReader();
        var list = new List<(byte, byte?, byte, string, string?)>();
        while (r.Read())
        {
            list.Add((r.GetByte(0), r.IsDBNull(1) ? null : r.GetByte(1), r.GetByte(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
        }

        return list;
    }

    public sealed record OutboxRow(long Id, int ChannelId, string Kind, byte Level, byte Status, int Attempts, string Payload, string? LastError, DateTime NextAttemptUtc);

    public static List<OutboxRow> Outbox(long alertId)
    {
        using var c = Open();
        using var cmd = new SqlCommand("SELECT NotificationId, ChannelId, Kind, [Level], Status, Attempts, Payload, LastError, NextAttemptUtc FROM alr.NotificationOutbox WHERE AlertId = @a ORDER BY NotificationId", c);
        cmd.Parameters.AddWithValue("@a", alertId);
        using var r = cmd.ExecuteReader();
        var list = new List<OutboxRow>();
        while (r.Read())
        {
            list.Add(new OutboxRow(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetByte(3), r.GetByte(4), r.GetInt32(5), r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7), r.GetDateTime(8)));
        }

        return list;
    }
}

/// <summary>An alert store that reports only the ATMs a test chose as silent, so tests never touch the other ATMs in the shared database.</summary>
internal sealed class ScopedStore(string cs, string checkpoint) : AlertStore(cs, checkpoint)
{
    public List<int> Silent { get; } = [];

    public int? ActiveAtms { get; set; }

    protected override bool IsInScope(int atmId) => Db.Mine.ContainsKey(atmId);

    public override Task<IReadOnlyList<int>> GetSilentAtmIdsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<int>>([.. Silent]);

    public override Task<int> CountActiveAtmsAsync(CancellationToken ct) => Task.FromResult(ActiveAtms ?? 1000);
}

internal sealed class RecordingSink : IAlertChangeSink
{
    public List<long> Changed { get; } = [];

    public Task ChangedAsync(long alertId, CancellationToken ct)
    {
        lock (Changed)
        {
            Changed.Add(alertId);
        }

        return Task.CompletedTask;
    }
}

/// <summary>An engine wired to the test database and a clock the test controls.</summary>
internal sealed class Rig
{
    // whole milliseconds: the database stores datetime2(3), and a value rounded up would look like the future
    public ManualClock Clock { get; } = new(new DateTimeOffset(DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond, TimeSpan.Zero));

    public ScopedStore Store { get; } = new(TestDb.Worker!, CheckpointName);

    /// <summary>A checkpoint of its own, so a rig never moves the real engine's read position.</summary>
    public static readonly string CheckpointName = "test-" + Guid.NewGuid().ToString("N")[..12];

    public RecordingSink Sink { get; } = new();

    public EngineStatus Status { get; } = new();

    public AlertProcessor Processor { get; }

    public AlertingOptions Options { get; }

    public Rig(Action<AlertingOptions>? configure = null)
    {
        Db.Exec("DELETE o FROM alr.NotificationOutbox o JOIN alr.NotificationChannels c ON c.ChannelId = o.ChannelId WHERE c.Region = @r", ("@r", Db.RunRegion));   // nothing from an earlier test may be claimed or counted
        Db.Exec("IF NOT EXISTS (SELECT 1 FROM alr.EngineCheckpoint WHERE Name = @n) INSERT alr.EngineCheckpoint (Name, ReceivedUtc, EventId) VALUES (@n, SYSUTCDATETIME(), '00000000-0000-0000-0000-000000000000')", ("@n", CheckpointName));
        Options = new AlertingOptions { Enabled = true, CheckpointName = CheckpointName, SettleDelay = TimeSpan.Zero, SilentSweepInterval = TimeSpan.Zero, BatchSize = 500 };
        configure?.Invoke(Options);
        Processor = new AlertProcessor(Store, Microsoft.Extensions.Options.Options.Create(Options), Clock, Sink, Status, NullLogger<AlertProcessor>.Instance);
        Store.SetCursorAsync(new EventCursor(Now.AddSeconds(-30), Guid.Empty), default).GetAwaiter().GetResult();
    }

    public DateTime Now => Clock.GetUtcNow().UtcDateTime;

    public Task ReloadAsync() => Processor.RefreshCachesAsync(true, default);

    public async Task<int> FeedAsync()
    {
        await Processor.RefreshCachesAsync(false, default);
        var total = 0;
        int n;
        while ((n = await Processor.FeedAsync(default)) > 0)
        {
            total += n;
        }

        return total;
    }

    public Task SweepAsync() => Processor.SweepAsync(default);

    public void Advance(TimeSpan by) => Clock.Advance(by);

    /// <summary>Stores a raising event "now" (as seen by the test clock) and feeds it.</summary>
    public async Task RaiseAsync(Db.Atm atm, int device, string condition, byte severity = 4, DateTime? occurred = null, bool replayed = false)
    {
        Advance(TimeSpan.FromSeconds(1));   // distinct arrival times, as in production, so the read position is unambiguous
        Db.Event(atm, device, "ConditionRaised", condition, severity, occurred ?? Now.AddMilliseconds(-500), Now.AddMilliseconds(-100), replayed);
        await FeedAsync();
    }

    public async Task ClearAsync(Db.Atm atm, int device, string condition, DateTime? occurred = null)
    {
        Advance(TimeSpan.FromSeconds(1));
        Db.Event(atm, device, "ConditionCleared", condition, 1, occurred ?? Now.AddMilliseconds(-500), Now.AddMilliseconds(-100));
        await FeedAsync();
    }
}
