using System.Net;
using System.Text.Json;
using Atm360.Api.Contracts;
using Atm360.Api.Endpoints;

namespace Atm360.Api.Tests;

/// <summary>
/// Phase S7: CIM cash-unit snapshots. Uses a synthetic replay fixture built from the four logical units confirmed on the DN200V lab ATM (5, 8, 9, 10).
/// Agent 0.3.0 does not publish these snapshots; the tests prove the server side only.
/// </summary>
public class CashAcceptorTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private sealed record Fixture(string TerminalId, string Device, List<CashAcceptorUnitDto> Units);

    private static Fixture Load()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "dn200v-cim-confirmed-units.json")));
        var r = doc.RootElement;
        var device = r.GetProperty("device").GetString()!;
        var units = r.GetProperty("units").EnumerateArray().Select(u => new CashAcceptorUnitDto(
            device, u.GetProperty("logicalUnitNumber").GetInt32(), u.GetProperty("physicalUnitId").GetString(), u.GetProperty("unitType").GetString(),
            u.GetProperty("currency").GetString(), Int(u, "denomination"), Int(u, "count"), Int(u, "capacity"), Int(u, "lowThreshold"), u.GetProperty("cashState").GetInt32())).ToList();
        return new Fixture(r.GetProperty("terminalId").GetString()!, device, units);
    }

    private static int? Int(JsonElement e, string name) => e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).GetInt32();

    private static CashAcceptorUnitDto Unit(int n = 1, int? count = 10, int state = 1) => new("CIM", n, "P" + n, "Cassette", "AED", 100, count, null, null, state);

    // ------------------------------------------------------------------------------------------------ pure rules (run everywhere)

    [Fact]
    public void The_confirmed_dn200v_fixture_is_valid_and_holds_only_the_four_confirmed_units()
    {
        var fx = Load();
        Assert.Null(CashAcceptorEndpoints.Validate(fx.Units));
        Assert.Equal([5, 8, 9, 10], fx.Units.Select(u => u.LogicalUnitNumber).ToArray());
        Assert.All(fx.Units, u => Assert.Null(u.Capacity));   // nothing was read, nothing is invented
        Assert.Equal([57, 4, 4, 0], fx.Units.Select(u => u.Count!.Value).ToArray());
        Assert.Equal([1, 2, 2, 3], fx.Units.Select(u => u.CashState).ToArray());
    }


    [Fact]
    public void Bad_units_are_refused_with_a_reason()
    {
        Assert.NotNull(CashAcceptorEndpoints.Validate([]));
        Assert.NotNull(CashAcceptorEndpoints.Validate([Unit(count: -1)]));
        Assert.NotNull(CashAcceptorEndpoints.Validate([Unit(state: 10)]));
        Assert.NotNull(CashAcceptorEndpoints.Validate([Unit() with { Currency = "aed" }]));
        Assert.NotNull(CashAcceptorEndpoints.Validate([Unit() with { UnitType = "Wallet" }]));
        Assert.NotNull(CashAcceptorEndpoints.Validate([Unit() with { Capacity = 0 }]));
        Assert.NotNull(CashAcceptorEndpoints.Validate([Unit(1), Unit(1)]));
        Assert.NotNull(CashAcceptorEndpoints.Validate([Unit() with { LogicalName = "" }]));
        Assert.Null(CashAcceptorEndpoints.Validate([Unit(count: null, state: 0) with { Currency = null, Denomination = null }]));   // an unreadable unit is valid, as Unknown
    }

    // ------------------------------------------------------------------------------------------------ database backed

    private static (Db.SeededAtm Atm, int Device) SeedCim(string name = "CIM")
    {
        var atm = Db.SeedAtm(Db.Unique("CIM"));
        var dev = Db.Scalar<int>("INSERT core.ATMDevice (AtmId, DeviceClass, LogicalName) OUTPUT INSERTED.DeviceId VALUES (@a, 8, @n)", ("@a", atm.AtmId), ("@n", name));
        return (atm, dev);
    }

    private static Task<HttpResponseMessage> Post(HttpClient c, string terminal, DateTimeOffset at, IEnumerable<CashAcceptorUnitDto> units) =>
        c.PostJsonAsync("/api/v1/ingest/cash-units", new CashAcceptorSnapshotRequest { TerminalId = terminal, ObservedUtc = at, Units = [.. units] });

    [SqlFact]
    public async Task The_four_confirmed_dn200v_units_are_stored_exactly_as_reported_and_read_back()
    {
        var (atm, _) = SeedCim("DN200V-LAB01-CIM");
        var fx = Load();
        var agent = f.AgentClient(atm.TerminalId);
        var r = await Post(agent, atm.TerminalId, DateTimeOffset.UtcNow.AddSeconds(-5), fx.Units);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var res = await r.ReadAsync<CashAcceptorSnapshotResult>();
        Assert.Equal((4, 0), (res.Accepted, res.Skipped));

        var read = await f.ClientFor("vera", ["Viewer"], [atm.Region]).GetAsync($"/api/v1/atms/{atm.TerminalId}/cash-units");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var units = await read.ReadAsync<List<CashAcceptorUnitView>>();
        Assert.Equal([5, 8, 9, 10], units.Select(u => u.LogicalUnitNumber).ToArray());
        Assert.Equal([57, 4, 4, 0], units.Select(u => u.Count!.Value).ToArray());
        Assert.Equal(["Ok", "Low", "Low", "Empty"], units.Select(u => u.CashState).ToArray());
        Assert.Equal(new string?[] { null, "AED", "AED", "AED" }, units.Select(u => u.Currency).ToArray());
        Assert.Equal(new int?[] { null, 100, 500, 1000 }, units.Select(u => u.Denomination).ToArray());
        Assert.All(units, u => { Assert.Null(u.Capacity); Assert.Null(u.PercentFull); });
        Assert.All(units, u => Assert.Equal("DN200V-LAB01-CIM", u.Device));
    }

    [SqlFact]
    public async Task A_replayed_snapshot_changes_nothing_and_an_older_one_is_ignored()
    {
        var (atm, _) = SeedCim();
        var agent = f.AgentClient(atm.TerminalId);
        var t = DateTimeOffset.UtcNow.AddMinutes(-10);
        Assert.Equal(HttpStatusCode.OK, (await Post(agent, atm.TerminalId, t, [Unit(1, 10)])).StatusCode);
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM core.CashAcceptorUnitHistory WHERE AtmId = @a", ("@a", atm.AtmId)));

        await Post(agent, atm.TerminalId, t, [Unit(1, 10)]);                       // replay
        await Post(agent, atm.TerminalId, t.AddMinutes(1), [Unit(1, 10)]);          // same values later
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM core.CashAcceptorUnitHistory WHERE AtmId = @a", ("@a", atm.AtmId)));

        await Post(agent, atm.TerminalId, t.AddMinutes(5), [Unit(1, 3, 2)]);        // changed
        Assert.Equal(2, Db.Scalar<int>("SELECT COUNT(*) FROM core.CashAcceptorUnitHistory WHERE AtmId = @a", ("@a", atm.AtmId)));
        await Post(agent, atm.TerminalId, t.AddMinutes(-5), [Unit(1, 99)]);         // older than what is held
        Assert.Equal(3, Db.Scalar<int>("SELECT NoteCount FROM core.CashAcceptorUnit u JOIN core.ATMDevice d ON d.DeviceId = u.DeviceId WHERE d.AtmId = @a", ("@a", atm.AtmId)));
    }

    [SqlFact]
    public async Task An_unknown_device_is_skipped_not_invented_and_an_unreadable_count_stays_null()
    {
        var (atm, _) = SeedCim("CIM");
        var agent = f.AgentClient(atm.TerminalId);
        var res = await (await Post(agent, atm.TerminalId, DateTimeOffset.UtcNow.AddSeconds(-5), [Unit(1, null, 0), Unit(2) with { LogicalName = "NOT-REGISTERED" }])).ReadAsync<CashAcceptorSnapshotResult>();
        Assert.Equal((1, 1), (res.Accepted, res.Skipped));
        Assert.Null(Db.Scalar<int?>("SELECT NoteCount FROM core.CashAcceptorUnit u JOIN core.ATMDevice d ON d.DeviceId = u.DeviceId WHERE d.AtmId = @a", ("@a", atm.AtmId)));
        Assert.Equal(0, Db.Scalar<int>("SELECT COUNT(*) FROM core.ATMDevice WHERE AtmId = @a AND LogicalName = N'NOT-REGISTERED'", ("@a", atm.AtmId)));
    }

    [SqlFact]
    public async Task A_certificate_for_another_terminal_is_refused_and_a_user_outside_the_region_sees_nothing()
    {
        var (atm, _) = SeedCim();
        var other = Db.SeedAtm(Db.Unique("CIM"));
        var wrong = await Post(f.AgentClient(other.TerminalId), atm.TerminalId, DateTimeOffset.UtcNow, [Unit()]);
        Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);
        var peek = await f.ClientFor("vera", ["Viewer"], ["SOMEWHERE-ELSE"]).GetAsync($"/api/v1/atms/{atm.TerminalId}/cash-units");
        Assert.Equal(HttpStatusCode.NotFound, peek.StatusCode);
    }

    [SqlFact]
    public async Task The_old_cash_endpoint_is_unchanged_and_still_does_not_take_cim_units()
    {
        var (atm, _) = SeedCim();
        var agent = f.AgentClient(atm.TerminalId);
        var r = await agent.PostJsonAsync("/api/v1/ingest/cash", new CashLevelReportRequest { TerminalId = atm.TerminalId, ObservedUtc = DateTimeOffset.UtcNow.AddSeconds(-5), Units = [new(8, "CIM", 1, 1, "AED", 100, 4, 2000, 100, 2000, 2)] });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var res = await r.ReadAsync<CashLevelReportResult>();
        Assert.Equal((0, 1), (res.Accepted, res.Skipped));   // documented gap: CIM units belong on /ingest/cash-units
    }
}
