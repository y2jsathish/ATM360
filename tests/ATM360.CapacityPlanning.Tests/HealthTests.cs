using Atm360.AssetManagement;

namespace Atm360.CapacityPlanning.Tests;

public class HealthTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static Asset A(string? terminal, AssetState state = AssetState.Active, string bank = "BANKA", string region = "North", FleetVendor vendor = FleetVendor.Ncr) => new()
    {
        Id = Guid.NewGuid(), BankCode = bank, RegionCode = region, AssetTag = "T" + Guid.NewGuid().ToString("N")[..8], Vendor = vendor, Model = "M", SerialNumber = "S" + Guid.NewGuid().ToString("N")[..8],
        TerminalId = terminal, State = state, CreatedUtc = Now, CreatedBy = "t", ModifiedUtc = Now,
    };

    private static TerminalStatus S(string id, LiveConnectivity c, LiveOperational o, double sinceHoursAgo = 1) => new(id, c, o, Now.AddHours(-sinceHoursAgo));

    [Theory]
    [InlineData(LiveConnectivity.Connected, LiveOperational.InService, HealthClass.InService)]
    [InlineData(LiveConnectivity.Connected, LiveOperational.Degraded, HealthClass.Degraded)]
    [InlineData(LiveConnectivity.Connected, LiveOperational.OutOfService, HealthClass.OutOfService)]
    [InlineData(LiveConnectivity.Connected, LiveOperational.Maintenance, HealthClass.Maintenance)]
    [InlineData(LiveConnectivity.Connected, LiveOperational.Unknown, HealthClass.Unknown)]
    [InlineData(LiveConnectivity.Silent, LiveOperational.InService, HealthClass.Silent)]
    [InlineData(LiveConnectivity.Disconnected, LiveOperational.InService, HealthClass.Disconnected)]
    [InlineData(LiveConnectivity.Unknown, LiveOperational.InService, HealthClass.Unknown)]
    public void Classification(LiveConnectivity c, LiveOperational o, HealthClass expected) => Assert.Equal(expected, HealthCalculator.Classify(S("X", c, o)));

    [Fact]
    public void A_missing_status_is_its_own_class()
    {
        Assert.Equal(HealthClass.NoStatus, HealthCalculator.Classify(null));
    }

    [Fact]
    public void Availability_leaves_out_maintenance_unknown_and_missing()
    {
        Assert.Null(HealthCalculator.Availability(0, 0, 0, 0, 0));
        Assert.Equal(75.0, HealthCalculator.Availability(2, 1, 1, 0, 0)!.Value);
        Assert.Equal(100.0, HealthCalculator.Availability(5, 0, 0, 0, 0)!.Value);
        Assert.Equal(0.0, HealthCalculator.Availability(0, 0, 1, 1, 1)!.Value);
    }

    [Fact]
    public void The_report_counts_operational_assets_only_and_keeps_unlinked_and_missing_apart()
    {
        var assets = new[]
        {
            A("A1"), A("A2"), A("A3"), A("A4"), A(null), A("A6"), A("A7", AssetState.Maintenance), A("A8", AssetState.InStock), A("A9", AssetState.Decommissioned), A("A10"),
        };
        var statuses = new[]
        {
            S("A1", LiveConnectivity.Connected, LiveOperational.InService), S("A2", LiveConnectivity.Connected, LiveOperational.Degraded), S("A3", LiveConnectivity.Connected, LiveOperational.OutOfService, 30),
            S("A4", LiveConnectivity.Disconnected, LiveOperational.Unknown, 5), S("a6", LiveConnectivity.Silent, LiveOperational.InService, 2), S("A7", LiveConnectivity.Connected, LiveOperational.InService), S("A8", LiveConnectivity.Connected, LiveOperational.InService),
        };
        var r = HealthCalculator.Build(assets, statuses, Now, false);
        var t = r.Total;
        Assert.Equal(8, t.Assets);   // not InStock and not Decommissioned
        Assert.Equal((1, 1, 1, 1, 1, 1), (t.InService, t.Degraded, t.OutOfService, t.Disconnected, t.Silent, t.Maintenance));
        Assert.Equal(1, t.Unlinked);
        Assert.Equal(1, t.NoStatus);   // A10 has no status row
        Assert.Equal(40.0, t.Availability!.Value);   // 2 up of 5 (in service, degraded, out of service, disconnected, silent)
        Assert.Equal(new[] { "A3", "A4", "A6" }, r.LongestOutages.Select(o => o.TerminalId).ToArray());
        Assert.Equal(30.0, r.LongestOutages[0].Hours);
    }

    [Fact]
    public void A_maintenance_asset_counts_as_maintenance_whatever_the_live_status_says()
    {
        var r = HealthCalculator.Build([A("M1", AssetState.Maintenance)], [S("M1", LiveConnectivity.Disconnected, LiveOperational.OutOfService)], Now, false);
        Assert.Equal(1, r.Total.Maintenance);
        Assert.Equal(0, r.Total.Disconnected);
        Assert.Empty(r.LongestOutages);
    }

    [Fact]
    public void Groups_are_sorted_and_carry_their_own_availability()
    {
        var assets = new[] { A("B1", bank: "bankb", region: "South", vendor: FleetVendor.Oki), A("A1"), A("A2") };
        var statuses = new[] { S("B1", LiveConnectivity.Disconnected, LiveOperational.Unknown), S("A1", LiveConnectivity.Connected, LiveOperational.InService), S("A2", LiveConnectivity.Connected, LiveOperational.InService) };
        var r = HealthCalculator.Build(assets, statuses, Now, true);
        Assert.True(r.Truncated);
        Assert.Equal(new[] { "BANKA", "BANKB" }, r.ByBank.Select(g => g.Key).ToArray());
        Assert.Equal(100.0, r.ByBank[0].Counts.Availability!.Value);
        Assert.Equal(0.0, r.ByBank[1].Counts.Availability!.Value);
        Assert.Equal(new[] { "North", "South" }, r.ByRegion.Select(g => g.Key).ToArray());
        Assert.Equal(new[] { "Ncr", "Oki" }, r.ByVendor.Select(g => g.Key).ToArray());
    }

    [Fact]
    public void Options_validate()
    {
        Assert.Empty(new CapacityOptions { Enabled = true }.Validate());
        Assert.Equal(5, new CapacityOptions { MaxAssets = 1, RefreshAgeYears = 0, ForecastQuarters = 0, GrowthMonths = 1, SnapshotInterval = TimeSpan.FromSeconds(5) }.Validate().Count());
    }

    [Fact]
    public void Enum_values_match_the_stored_reference_values()
    {
        Assert.Equal(new byte[] { 0, 1, 2, 3 }, Enum.GetValues<LiveConnectivity>().Select(v => (byte)v).ToArray());
        Assert.Equal(new byte[] { 0, 1, 2, 3, 4 }, Enum.GetValues<LiveOperational>().Select(v => (byte)v).ToArray());
    }
}
