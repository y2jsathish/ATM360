using Atm360.AssetManagement;
using Atm360.Compliance;

namespace Atm360.CapacityPlanning.Tests;

public class CapacityTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 8, 0, 0, TimeSpan.Zero);
    private static readonly CapacityOptions O = new() { Enabled = true, RefreshAgeYears = 7, ForecastQuarters = 4, GrowthMonths = 6 };

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static Asset A(DateTimeOffset? commissioned, AssetState state = AssetState.Active, string bank = "BANKA", string model = "SelfServ 84", DateTimeOffset? modified = null, string? terminal = null) => new()
    {
        Id = Guid.NewGuid(), BankCode = bank, RegionCode = "North", AssetTag = "T" + Guid.NewGuid().ToString("N")[..8], Vendor = FleetVendor.Ncr, Model = model, SerialNumber = "S" + Guid.NewGuid().ToString("N")[..8],
        TerminalId = terminal, State = state, CommissionedUtc = commissioned, CreatedUtc = commissioned ?? Now.AddYears(-1), CreatedBy = "t", ModifiedUtc = modified ?? commissioned ?? Now,
    };

    private static ModelLifecycle Model(string pattern, DateTimeOffset? support) => new() { Id = Guid.NewGuid(), Vendor = FleetVendor.Ncr, ModelPattern = pattern, EndOfSupportUtc = support, UpdatedBy = "t", UpdatedUtc = Now };

    private static RefreshPlan Plan(string bank, int year, int quarter, int units) => new() { Id = Guid.NewGuid(), BankCode = bank, Year = year, Quarter = quarter, Units = units, UpdatedBy = "t", UpdatedUtc = Now };

    [Fact]
    public void Quarter_labels()
    {
        Assert.Equal("2026-Q4", CapacityPlanner.QuarterLabel(new DateTimeOffset(2026, 12, 31, 23, 0, 0, TimeSpan.Zero)));
        Assert.Equal("2027-Q1", CapacityPlanner.QuarterLabel(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal("2026-Q3", CapacityPlanner.QuarterLabel(2026, 3));
    }

    [Fact]
    public void Age_and_end_of_support_decide_the_period_and_the_earlier_one_wins()
    {
        var assets = new[]
        {
            A(Now.AddYears(-8)),                                  // 7 years passed: overdue by age
            A(Now.AddYears(-7).AddMonths(-2)),                     // seven years ended two months ago
            A(Now.AddYears(-3), model: "Old 1"),                   // age would be 4 years away, but support ends 2027-Q2
            A(Now.AddYears(-3), model: "New 1"),                   // nothing in the window
            A(Now.AddYears(-9), AssetState.Decommissioned),        // not operational: ignored
        };
        var models = new[] { Model("Old*", new DateTimeOffset(2027, 5, 1, 0, 0, 0, TimeSpan.Zero)), Model("New*", Now.AddYears(5)) };
        var f = CapacityPlanner.Refresh(assets, models, [], Now, O);
        Assert.Equal(4, f.LiveAssets);
        Assert.Equal(2, f.Overdue);
        var support = f.Rows.Single(r => r.Period == "2027-Q2");
        Assert.Equal((1, 0, 1), (support.Due, support.DueByAge, support.DueByEndOfSupport));
        Assert.Equal("Overdue", f.Rows[0].Period);
        Assert.Equal(2, f.Rows[0].Due);
    }

    [Fact]
    public void Plans_are_compared_with_what_falls_due_and_outside_the_window_is_ignored()
    {
        var q = new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var assets = new[] { A(q.AddYears(-7)), A(q.AddYears(-7).AddDays(5)), A(q.AddYears(-7).AddDays(9), bank: "BANKB") };
        var plans = new[] { Plan("banka", 2027, 1, 1), Plan("BANKA", 2027, 1, 0) .WithBank("BANKC"), Plan("BANKA", 2035, 1, 9) };
        var f = CapacityPlanner.Refresh(assets, [], plans, Now, O);
        var a = f.Rows.Single(r => r.BankCode == "BANKA" && r.Period == "2027-Q1");
        Assert.Equal((2, 1, 1), (a.Due, a.Planned, a.Gap));
        var b = f.Rows.Single(r => r.BankCode == "BANKB");
        Assert.Equal((1, 0, 1), (b.Due, b.Planned, b.Gap));
        var c = f.Rows.Single(r => r.BankCode == "BANKC");
        Assert.Equal((0, 0, -0), (c.Due, c.Planned, c.Gap));
        Assert.DoesNotContain(f.Rows, r => r.Period.StartsWith("2035", StringComparison.Ordinal));
    }

    [Fact]
    public void Growth_uses_complete_past_months_and_projects_the_net_change()
    {
        var assets = new List<Asset>();
        for (var i = 0; i < 6; i++)
        {
            assets.Add(A(new DateTimeOffset(2026, 7, 10, 0, 0, 0, TimeSpan.Zero)));   // six added in July
        }

        assets.Add(A(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero)));      // the current month is not counted
        assets.Add(A(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero), AssetState.Decommissioned, modified: new DateTimeOffset(2026, 8, 3, 0, 0, 0, TimeSpan.Zero)));
        var g = CapacityPlanner.Growth(assets, Now, 6, 2);
        Assert.Equal(7, g.CurrentAssets);
        Assert.Equal(new[] { "2026-06", "2026-07", "2026-08", "2026-09", "2026-10", "2026-11" }, g.History.Select(h => h.Month).ToArray());
        Assert.Equal(6, g.History.Single(h => h.Month == "2026-07").Added);
        Assert.Equal(1, g.History.Single(h => h.Month == "2026-08").Removed);
        Assert.Equal(1.0, g.AverageAddedPerMonth);
        Assert.Equal(0.17, g.AverageRemovedPerMonth);
        Assert.Equal(new[] { "2027-01", "2027-02" }, g.Projection.Select(p => p.Month).ToArray());
        Assert.Equal(new[] { 8, 9 }, g.Projection.Select(p => p.ExpectedAssets).ToArray());   // 7 + 0.83 per month, rounded
    }

    [Fact]
    public async Task The_service_saves_one_plan_per_bank_and_quarter_with_revisions_and_scope()
    {
        var clock = new Clock(Now);
        var store = new InMemoryAssetStore();
        var assets = new AssetService(store, new FleetManagementOptions { Enabled = true }, clock);
        var cap = new InMemoryCapacityStore();
        var svc = new CapacityService(assets, new InMemoryVendorStore(), cap, O, clock);
        var bankA = new FleetScope(Banks: new HashSet<string> { "BANKA" });

        var p = (await svc.SavePlanAsync(null, "banka", 2027, 2, 40, "Budget approved", 0, "alice", bankA, Ct)).Value!;
        Assert.Equal("BANKA", p.BankCode);
        Assert.Equal(FleetError.Duplicate, (await svc.SavePlanAsync(null, "BANKA", 2027, 2, 10, null, 0, "alice", bankA, Ct)).Error);
        Assert.Equal(FleetError.NotAllowed, (await svc.SavePlanAsync(null, "BANKB", 2027, 2, 10, null, 0, "alice", bankA, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await svc.SavePlanAsync(null, "BANKA", 2025, 2, 10, null, 0, "alice", bankA, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await svc.SavePlanAsync(null, "BANKA", 2027, 5, 10, null, 0, "alice", bankA, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await svc.SavePlanAsync(null, "BANKA", 2027, 3, -1, null, 0, "alice", bankA, Ct)).Error);

        Assert.Equal(FleetError.Conflict, (await svc.SavePlanAsync(p.Id, "BANKA", 2027, 2, 50, null, 9, "bob", bankA, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await svc.SavePlanAsync(p.Id, "BANKA", 2027, 3, 50, null, 1, "bob", bankA, Ct)).Error);   // the quarter cannot change
        var updated = (await svc.SavePlanAsync(p.Id, "BANKA", 2027, 2, 50, null, 1, "bob", bankA, Ct)).Value!;
        Assert.Equal((50, 2L, "bob"), (updated.Units, updated.Revision, updated.UpdatedBy));
        Assert.Equal(FleetError.NotAllowed, (await svc.SavePlanAsync(p.Id, "BANKA", 2027, 2, 50, null, 2, "bob", new FleetScope(Banks: new HashSet<string> { "BANKB" }), Ct)).Error);
        Assert.Empty(await svc.PlansAsync(null, new FleetScope(Banks: new HashSet<string> { "BANKB" }), Ct));
        Assert.Single(await svc.PlansAsync("banka", bankA, Ct));
    }

    [Fact]
    public async Task Off_by_default_for_writes()
    {
        var clock = new Clock(Now);
        var assets = new AssetService(new InMemoryAssetStore(), new FleetManagementOptions { Enabled = true }, clock);
        var svc = new CapacityService(assets, new InMemoryVendorStore(), new InMemoryCapacityStore(), new CapacityOptions(), clock);
        Assert.Equal(FleetError.Disabled, (await svc.SavePlanAsync(null, "BANKA", 2027, 1, 1, null, 0, "alice", FleetScope.All, Ct)).Error);
    }

    [Fact]
    public async Task Health_snapshots_are_saved_per_bank_and_respect_scope()
    {
        var clock = new Clock(Now);
        var store = new InMemoryAssetStore();
        var assets = new AssetService(store, new FleetManagementOptions { Enabled = true }, clock);
        foreach (var a in new[] { A(Now.AddYears(-1), bank: "BANKA", terminal: "A1"), A(Now.AddYears(-1), bank: "BANKB", terminal: "B1") })
        {
            await store.AddAsync(a, new AssetStateChange(a.Id, null, AssetState.Active, Now, "t", null, null, null), Ct);
        }

        var status = new InMemoryFleetStatusSource();
        status.Items.Add(new TerminalStatus("A1", LiveConnectivity.Connected, LiveOperational.InService, Now.AddHours(-1)));
        status.Items.Add(new TerminalStatus("B1", LiveConnectivity.Disconnected, LiveOperational.Unknown, Now.AddHours(-3)));
        var svc = new FleetHealthService(assets, status, new InMemoryCapacityStore(), O, clock);

        var report = await svc.ReportAsync(FleetScope.All, null, null, null, Ct);
        Assert.Equal(2, report.Total.Assets);
        Assert.Equal(50.0, report.Total.Availability!.Value);
        Assert.Equal("B1", Assert.Single(report.LongestOutages).TerminalId);

        var bankA = new FleetScope(Banks: new HashSet<string> { "BANKA" });
        Assert.Equal(1, (await svc.ReportAsync(bankA, null, null, null, Ct)).Total.Assets);

        var taken = await svc.TakeSnapshotsAsync("job", FleetScope.All, Ct);
        Assert.Equal(new[] { "BANKA", "BANKB" }, taken.Select(s => s.BankCode).ToArray());
        Assert.Equal(100.0, taken[0].Counts.Availability!.Value);
        Assert.Equal(2, (await svc.SnapshotsAsync(null, 10, FleetScope.All, Ct)).Count);
        Assert.Equal("BANKA", Assert.Single(await svc.SnapshotsAsync(null, 10, bankA, Ct)).BankCode);
    }
}

internal static class PlanExtensions
{
    public static RefreshPlan WithBank(this RefreshPlan p, string bank) => p with { BankCode = bank };
}
