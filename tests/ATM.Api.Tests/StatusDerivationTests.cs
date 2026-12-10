using Atm360.Api.Contracts;
using Atm360.Api.Services;
using Atm360.Server.Data;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Tests;

/// <summary>The pure rules that turn agent events into the latest ATM and device status.</summary>
public class StatusRulesTests
{
    private static readonly DateTime T0 = new(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);

    private static HardwareEvent Ev(int sec, string type, byte? state = null, byte cls = 3, params (string K, string V)[] attrs) => new()
    {
        OccurredUtc = T0.AddSeconds(sec),
        AgentSequence = sec + 1,
        EventType = type,
        EventClass = cls,
        DeviceState = state,
        Attributes = attrs.Length == 0 ? null : System.Text.Json.JsonSerializer.Serialize(attrs.ToDictionary(a => a.K, a => a.V)),
    };

    private static HardwareEvent AtmState(int sec, string current, string? reason = null, string? detail = null, bool stale = false)
    {
        var a = new List<(string, string)> { ("previous", "None"), ("current", current), ("stale", stale ? "true" : "false") };
        if (reason is not null)
        {
            a.Add(("reason", reason));
        }

        if (detail is not null)
        {
            a.Add(("detail", detail));
        }

        return Ev(sec, "AtmStateChanged", null, StatusRules.AgentClass, [.. a]);
    }

    [Fact]
    public void The_latest_atm_state_wins_and_carries_the_reason()
    {
        var r = StatusRules.LatestAtmState([AtmState(10, "OutOfService", "CriticalDeviceDown", "dispenser offline"), AtmState(5, "InService"), AtmState(20, "Degraded", "WarningRaised")]);
        Assert.NotNull(r);
        Assert.Equal(2, r!.State);
        Assert.Equal("WarningRaised", r.Reason);
        Assert.Equal(T0.AddSeconds(20), r.ObservedUtc);

        var oos = StatusRules.LatestAtmState([AtmState(1, "OutOfService", "CriticalDeviceDown", "dispenser offline", stale: true)]);
        Assert.Equal((byte)3, oos!.State);
        Assert.Equal("CriticalDeviceDown: dispenser offline [stale]", oos.Reason);
    }

    [Fact]
    public void An_unknown_state_name_or_a_different_event_is_ignored()
    {
        Assert.Null(StatusRules.LatestAtmState([AtmState(1, "Exploded")]));
        Assert.Null(StatusRules.LatestAtmState([Ev(1, "CashLow")]));
        Assert.Null(StatusRules.LatestAtmState([]));
    }

    [Fact]
    public void Conditions_are_raised_and_cleared_in_time_order_whatever_the_delivery_order()
    {
        var events = new[]
        {
            Ev(30, "ConditionCleared", 1, 5, ("condition", "Tamper")),
            Ev(10, "ConditionRaised", 1, 5, ("condition", "Tamper")),
            Ev(20, "ConditionRaised", 1, 5, ("condition", "DoorOpen")),
        };
        var f = StatusRules.Fold(new DeviceFold(null, [], null), events);
        Assert.NotNull(f);
        Assert.Equal(["DoorOpen"], f!.Conditions);
        Assert.Equal(T0.AddSeconds(30), f.ObservedUtc);
        Assert.Equal((byte)1, f.State);
    }

    [Fact]
    public void Events_not_newer_than_what_is_held_never_overwrite_it()
    {
        var held = new DeviceFold(5, ["HardwareError"], T0.AddSeconds(50));
        Assert.Null(StatusRules.Fold(held, [Ev(40, "ConditionCleared", 1, 5, ("condition", "HardwareError")), Ev(50, "ConditionCleared", 1, 5, ("condition", "HardwareError"))]));
        var f = StatusRules.Fold(held, [Ev(40, "ConditionCleared", 1, 5, ("condition", "HardwareError")), Ev(60, "ConditionRaised", 7, 5, ("condition", "Warning"))]);
        Assert.Equal(["HardwareError", "Warning"], f!.Conditions);
        Assert.Equal((byte)7, f.State);
    }

    [Fact]
    public void Events_that_say_nothing_about_state_or_conditions_change_nothing()
    {
        Assert.Null(StatusRules.Fold(new DeviceFold(null, [], null), [Ev(1, "CashLow"), Ev(2, "LinkChanged")]));
        Assert.Null(StatusRules.Fold(new DeviceFold(null, [], null), [Ev(1, "ConditionRaised", null, 5, ("condition", "Online"))]));
    }

    [Fact]
    public void A_state_without_conditions_keeps_the_state_and_reads_as_a_clear_alarm()
    {
        var f = StatusRules.Fold(new DeviceFold(null, [], null), [Ev(1, "DeviceStatusChanged", 6)]);
        var v = StatusRules.ToValues(2, f!);
        Assert.Equal((byte)6, v.State);
        Assert.Equal((byte)1, v.Alarm);
    }

    [Fact]
    public void Class_specific_flags_exist_only_for_the_classes_they_describe()
    {
        var f = new DeviceFold(1, ["Tamper", "SafeOpen"], T0);
        var siu = StatusRules.ToValues(6, f);
        Assert.True(siu.TamperActive);
        Assert.True(siu.AnyDoorOpen);
        Assert.True(siu.SafeOpen);
        Assert.Equal((byte)2, siu.Alarm);

        var reader = StatusRules.ToValues(1, f);
        Assert.Null(reader.TamperActive);
        Assert.Null(reader.AnyDoorOpen);
        Assert.Null(reader.SafeOpen);
        Assert.Null(reader.PaperState);

        Assert.True(StatusRules.ToValues(2, f).SafeOpen);
    }

    [Fact]
    public void Paper_is_never_reported_ok_for_a_printer_that_is_not_online()
    {
        Assert.Equal((byte)3, StatusRules.ToValues(4, new DeviceFold(1, ["PaperOut"], T0)).PaperState);
        Assert.Equal((byte)2, StatusRules.ToValues(4, new DeviceFold(1, ["PaperLow"], T0)).PaperState);
        Assert.Equal((byte)1, StatusRules.ToValues(4, new DeviceFold(1, [], T0)).PaperState);
        Assert.Equal((byte)0, StatusRules.ToValues(4, new DeviceFold(2, [], T0)).PaperState);
    }

    [Fact]
    public void Detail_json_round_trips_and_bad_json_reads_as_no_conditions()
    {
        var v = StatusRules.ToValues(6, new DeviceFold(1, ["Tamper", "DoorOpen"], T0));
        Assert.Equal(["DoorOpen", "Tamper"], StatusRules.ConditionsFromDetail(v.DetailJson).Order());
        Assert.Empty(StatusRules.ConditionsFromDetail("{not json"));
        Assert.Empty(StatusRules.ConditionsFromDetail(null));
    }
}

/// <summary>The stored procedures and the whole path from an agent's events to the status an operator reads.</summary>
public class StatusDerivationDbTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private static (byte Conn, byte Oper, string? Reason, DateTime Since) Read(int atmId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Connectivity, Operational, StatusReason, StatusSinceUtc FROM core.ATM WHERE AtmId = @a";
        cmd.Parameters.AddWithValue("@a", atmId);
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        return (r.GetByte(0), r.GetByte(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetDateTime(3));
    }

    private static void Refresh(int atmId) => Db.Exec("EXEC core.usp_RefreshAtmStatus @AtmId = @a", ("@a", atmId));

    private static void Beat(int atmId, int secondsAgo) =>
        Db.Exec("UPDATE core.Heartbeat SET LastSeenUtc = DATEADD(SECOND, -@s, SYSUTCDATETIME()) WHERE AtmId = @a", ("@a", atmId), ("@s", secondsAgo));

    [SqlTheory]
    [InlineData(30, 1)]
    [InlineData(119, 1)]
    [InlineData(300, 2)]
    [InlineData(899, 2)]
    [InlineData(2000, 3)]
    public void Connectivity_follows_the_age_of_the_last_heartbeat(int ageSeconds, byte expected)
    {
        var atm = Db.SeedAtm(Db.Unique("C"), connectivity: 0);
        Beat(atm.AtmId, ageSeconds);
        Refresh(atm.AtmId);
        Assert.Equal(expected, Read(atm.AtmId).Conn);
    }

    [SqlFact]
    public void An_atm_that_never_sent_a_heartbeat_stays_unknown_and_recovery_is_noticed()
    {
        var atm = Db.SeedAtm(Db.Unique("C"), connectivity: 3);
        Db.Exec("DELETE core.Heartbeat WHERE AtmId = @a", ("@a", atm.AtmId));
        Refresh(atm.AtmId);
        Assert.Equal(0, Read(atm.AtmId).Conn);
        Db.Exec("INSERT core.Heartbeat (AtmId, LastSeenUtc, LastAgentSequence) VALUES (@a, SYSUTCDATETIME(), 1)", ("@a", atm.AtmId));
        Refresh(atm.AtmId);
        Assert.Equal(1, Read(atm.AtmId).Conn);
    }

    [SqlFact]
    public void The_status_time_moves_only_when_connectivity_or_operational_state_changes()
    {
        var atm = Db.SeedAtm(Db.Unique("C"), connectivity: 0, operational: 0);
        Refresh(atm.AtmId);
        var first = Read(atm.AtmId);
        Assert.Equal(1, first.Conn);
        Thread.Sleep(30);
        Refresh(atm.AtmId);
        Assert.Equal(first.Since, Read(atm.AtmId).Since);
        Beat(atm.AtmId, 300);
        Refresh(atm.AtmId);
        Assert.True(Read(atm.AtmId).Since > first.Since);
    }

    [SqlFact]
    public void A_silent_atm_keeps_its_last_operational_state()
    {
        var atm = Db.SeedAtm(Db.Unique("C"));
        Db.Exec("DECLARE @o DATETIME2(3) = SYSUTCDATETIME(); EXEC core.usp_ApplyAtmReportedState @AtmId = @a, @State = 3, @Reason = N'CriticalDeviceDown: x', @ObservedUtc = @o", ("@a", atm.AtmId));
        Beat(atm.AtmId, 5000);
        Refresh(atm.AtmId);
        var s = Read(atm.AtmId);
        Assert.Equal((byte)3, s.Conn);
        Assert.Equal((byte)3, s.Oper);
    }

    [SqlFact]
    public void A_maintenance_window_shows_maintenance_and_the_reported_state_returns_when_it_ends()
    {
        var atm = Db.SeedAtm(Db.Unique("M"));
        Db.Exec("DECLARE @o DATETIME2(3) = SYSUTCDATETIME(); EXEC core.usp_ApplyAtmReportedState @AtmId = @a, @State = 2, @Reason = N'WarningRaised', @ObservedUtc = @o", ("@a", atm.AtmId));
        Assert.Equal(2, Read(atm.AtmId).Oper);

        Db.Exec("UPDATE core.ATM SET MaintenanceStartUtc = DATEADD(MINUTE, -5, SYSUTCDATETIME()), MaintenanceEndUtc = DATEADD(MINUTE, 55, SYSUTCDATETIME()) WHERE AtmId = @a", ("@a", atm.AtmId));
        Refresh(atm.AtmId);
        var inWindow = Read(atm.AtmId);
        Assert.Equal(4, inWindow.Oper);
        Assert.Equal("Maintenance window", inWindow.Reason);

        Db.Exec("UPDATE core.ATM SET MaintenanceStartUtc = DATEADD(MINUTE, -65, SYSUTCDATETIME()), MaintenanceEndUtc = DATEADD(MINUTE, -5, SYSUTCDATETIME()) WHERE AtmId = @a", ("@a", atm.AtmId));
        Refresh(atm.AtmId);
        var after = Read(atm.AtmId);
        Assert.Equal(2, after.Oper);
        Assert.Equal("WarningRaised", after.Reason);
    }

    [SqlFact]
    public void An_active_tamper_is_never_hidden_by_a_maintenance_window()
    {
        var atm = Db.SeedAtm(Db.Unique("M"));
        Db.Exec("UPDATE core.ATM SET MaintenanceStartUtc = DATEADD(MINUTE, -5, SYSUTCDATETIME()), MaintenanceEndUtc = DATEADD(MINUTE, 55, SYSUTCDATETIME()) WHERE AtmId = @a", ("@a", atm.AtmId));
        Db.Exec("DECLARE @o DATETIME2(3) = SYSUTCDATETIME(); EXEC core.usp_ApplyAtmReportedState @AtmId = @a, @State = 3, @Reason = N'TamperActive: cabinet', @ObservedUtc = @o", ("@a", atm.AtmId));
        Assert.Equal(3, Read(atm.AtmId).Oper);
    }

    [SqlFact]
    public void An_older_operational_report_does_not_overwrite_a_newer_one()
    {
        var atm = Db.SeedAtm(Db.Unique("O"));
        Db.Exec("DECLARE @o DATETIME2(3) = DATEADD(MINUTE, -1, SYSUTCDATETIME()); EXEC core.usp_ApplyAtmReportedState @AtmId = @a, @State = 1, @Reason = N'', @ObservedUtc = @o", ("@a", atm.AtmId));
        Db.Exec("DECLARE @o DATETIME2(3) = DATEADD(MINUTE, -30, SYSUTCDATETIME()); EXEC core.usp_ApplyAtmReportedState @AtmId = @a, @State = 3, @Reason = N'old', @ObservedUtc = @o", ("@a", atm.AtmId));
        Assert.Equal(1, Read(atm.AtmId).Oper);
    }

    [SqlFact]
    public void An_unknown_operational_state_is_refused()
    {
        var atm = Db.SeedAtm(Db.Unique("O"));
        var ex = Assert.ThrowsAny<Exception>(() => Db.Exec("DECLARE @o DATETIME2(3) = SYSUTCDATETIME(); EXEC core.usp_ApplyAtmReportedState @AtmId = @a, @State = 9, @Reason = N'', @ObservedUtc = @o", ("@a", atm.AtmId)));
        Assert.Contains("operational state", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SqlFact]
    public void Device_status_ignores_older_observations_and_a_null_state_keeps_the_stored_one()
    {
        var atm = Db.SeedAtm(Db.Unique("D"));
        Db.Exec("DELETE core.DeviceStatus WHERE DeviceId = @d", ("@d", atm.DispenserId));
        const string call = "DECLARE @ob DATETIME2(3) = DATEADD(SECOND, @o, SYSUTCDATETIME()), @rc DATETIME2(3) = SYSUTCDATETIME(); EXEC core.usp_ApplyDeviceStatus @DeviceId = @d, @State = @s, @Alarm = @al, @ObservedUtc = @ob, @ReceivedUtc = @rc";
        Db.Exec(call, ("@d", atm.DispenserId), ("@s", (byte)5), ("@al", (byte)2), ("@o", -60));
        Db.Exec(call, ("@d", atm.DispenserId), ("@s", (byte)1), ("@al", (byte)1), ("@o", -120));   // older: ignored
        Assert.Equal(5, Db.Scalar<int>("SELECT State FROM core.DeviceStatus WHERE DeviceId = @d", ("@d", atm.DispenserId)));
        Db.Exec(call, ("@d", atm.DispenserId), ("@s", null), ("@al", (byte)1), ("@o", -30));        // newer, no state: state kept
        Assert.Equal(5, Db.Scalar<int>("SELECT State FROM core.DeviceStatus WHERE DeviceId = @d", ("@d", atm.DispenserId)));
        Assert.Equal(1, Db.Scalar<int>("SELECT Alarm FROM core.DeviceStatus WHERE DeviceId = @d", ("@d", atm.DispenserId)));
    }

    private static (int State, int Alarm) Dev(int deviceId) =>
        (Db.Scalar<int>("SELECT State FROM core.DeviceStatus WHERE DeviceId = @d", ("@d", deviceId)), Db.Scalar<int>("SELECT Alarm FROM core.DeviceStatus WHERE DeviceId = @d", ("@d", deviceId)));

    [SqlFact]
    public async Task The_derived_status_is_what_the_api_serves()
    {
        var region = Db.Unique("S");
        var atm = Db.SeedAtm(region, connectivity: 0, operational: 0);
        Db.Exec("DELETE core.DeviceStatus WHERE DeviceId = @d", ("@d", atm.DispenserId));
        Db.Exec("DECLARE @o DATETIME2(3) = SYSUTCDATETIME(); EXEC core.usp_ApplyAtmReportedState @AtmId = @a, @State = 3, @Reason = N'CriticalDeviceDown: dispenser is down', @ObservedUtc = @o", ("@a", atm.AtmId));
        Db.Exec("DECLARE @o DATETIME2(3) = SYSUTCDATETIME(); EXEC core.usp_ApplyDeviceStatus @DeviceId = @d, @State = 5, @Alarm = 2, @SafeOpen = 1, @ObservedUtc = @o, @ReceivedUtc = @o", ("@d", atm.DispenserId));
        var op = f.ClientFor("olivia", ["Operator"], [region]);
        var detail = await (await op.GetAsync($"/api/v1/atms/{atm.TerminalId}")).ReadAsync<AtmDetailDto>();
        Assert.Equal("OutOfService", detail.Summary.Operational);
        Assert.Equal("Connected", detail.Summary.Connectivity);
        Assert.Equal("CriticalDeviceDown: dispenser is down", detail.StatusReason);
        var dev = Assert.Single(detail.Devices, d => d.LogicalName == "CashDispenser");
        Assert.Equal(("HardwareError", "Raised", true), (dev.Status!.State, dev.Status.Alarm, dev.Status.SafeOpen));
        var summary = await (await op.GetAsync("/api/v1/fleet/summary")).ReadAsync<FleetSummaryDto>();
        Assert.Contains(summary.ByOperational, c => c.Name == "OutOfService" && c.Count >= 1);
    }

    private static IngestEventDto Evt(long seq, DateTimeOffset at, string type, string? device, int cls, int? state = null, params (string K, string V)[] attrs) => new()
    {
        EventId = Guid.NewGuid(), Sequence = seq, OccurredUtc = at, DeviceId = device, EventClass = cls, EventType = type, Severity = 3, DeviceState = state,
        Attributes = attrs.Length == 0 ? null : attrs.ToDictionary(a => a.K, a => a.V),
    };

    [SqlFact]
    public async Task Events_from_the_agent_become_the_status_an_operator_reads()
    {
        var region = Db.Unique("S");
        var atm = Db.SeedAtm(region, connectivity: 0, operational: 0);
        Db.Exec("DELETE core.DeviceStatus WHERE DeviceId = @d", ("@d", atm.DispenserId));
        Db.Exec("UPDATE core.Heartbeat SET LastSeenUtc = DATEADD(SECOND, -400, SYSUTCDATETIME()) WHERE AtmId = @a", ("@a", atm.AtmId));
        var agent = f.AgentClient(atm.TerminalId);
        var t = DateTimeOffset.UtcNow.AddMinutes(-5);

        var r = await agent.PostJsonAsync("/api/v1/ingest/events", new
        {
            terminalId = atm.TerminalId,
            events = new[]
            {
                Evt(1, t, "ConditionRaised", "CashDispenser", 5, 5, ("condition", "OutOfService"), ("detail", "dispenser is down")),
                Evt(2, t.AddSeconds(1), "AtmStateChanged", null, 5, null, ("previous", "None"), ("current", "OutOfService"), ("stale", "false"), ("reason", "CriticalDeviceDown"), ("detail", "dispenser is down")),
            },
        });
        Assert.Equal(2, (await r.ReadAsync<IngestEventsResult>()).Accepted);

        Assert.Equal((3, "CriticalDeviceDown: dispenser is down"), (Db.Scalar<int>("SELECT Operational FROM core.ATM WHERE AtmId = @a", ("@a", atm.AtmId)), Db.Scalar<string>("SELECT StatusReason FROM core.ATM WHERE AtmId = @a", ("@a", atm.AtmId))));
        Assert.Equal((5, 2), Dev(atm.DispenserId));   // HardwareError, Raised

        // recovery arrives out of order inside the next batch: the later event wins
        await agent.PostJsonAsync("/api/v1/ingest/events", new
        {
            terminalId = atm.TerminalId,
            events = new[]
            {
                Evt(5, t.AddMinutes(2), "AtmStateChanged", null, 5, null, ("previous", "OutOfService"), ("current", "InService"), ("stale", "false")),
                Evt(4, t.AddMinutes(1), "ConditionCleared", "CashDispenser", 5, 1, ("condition", "OutOfService")),
            },
        });
        Assert.Equal(1, Db.Scalar<int>("SELECT Operational FROM core.ATM WHERE AtmId = @a", ("@a", atm.AtmId)));
        Assert.Equal((1, 1), Dev(atm.DispenserId));   // Online, Clear

        // a late replay of the old failure does not bring it back
        await agent.PostJsonAsync("/api/v1/ingest/events", new
        {
            terminalId = atm.TerminalId,
            events = new[] { Evt(9, t.AddSeconds(30), "AtmStateChanged", null, 5, null, ("previous", "None"), ("current", "OutOfService"), ("stale", "false"), ("reason", "CriticalDeviceDown")) },
        });
        Assert.Equal(1, Db.Scalar<int>("SELECT Operational FROM core.ATM WHERE AtmId = @a", ("@a", atm.AtmId)));

        // connectivity comes from the sweep, not from events: 400 s of silence is Silent, then a heartbeat makes it Connected
        var sweep = new StatusSweepService(Environment.GetEnvironmentVariable("ATM360_TEST_WORKER_SQL") ?? TestDb.ConnectionString!, Options.Create(new StatusDerivationOptions()), new StatusSweepState(), TimeProvider.System, NullLogger<StatusSweepService>.Instance);
        await sweep.RefreshAsync(default);
        Assert.Equal(2, Db.Scalar<int>("SELECT Connectivity FROM core.ATM WHERE AtmId = @a", ("@a", atm.AtmId)));
        Db.Exec("UPDATE core.Heartbeat SET LastSeenUtc = SYSUTCDATETIME() WHERE AtmId = @a", ("@a", atm.AtmId));
        await sweep.RefreshAsync(default);
        Assert.Equal(1, Db.Scalar<int>("SELECT Connectivity FROM core.ATM WHERE AtmId = @a", ("@a", atm.AtmId)));
    }
}

public class StatusDerivationOptionsTests
{
    [Fact]
    public void The_sweep_interval_is_bounded()
    {
        Assert.Empty(new StatusDerivationOptions().Validate());
        Assert.NotEmpty(new StatusDerivationOptions { Interval = TimeSpan.Zero }.Validate());
        Assert.NotEmpty(new StatusDerivationOptions { Interval = TimeSpan.FromHours(1) }.Validate());
    }
}
