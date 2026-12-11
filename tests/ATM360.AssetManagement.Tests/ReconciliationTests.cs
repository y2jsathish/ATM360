namespace Atm360.AssetManagement.Tests;

public class ReconciliationTests
{
    private static Asset A(string serial, FleetVendor v = FleetVendor.Ncr, string? terminal = null, AssetState state = AssetState.InStock) => new()
    {
        Id = Guid.NewGuid(),
        BankCode = "B",
        RegionCode = "R",
        AssetTag = "TAG-" + serial,
        Vendor = v,
        Model = "M",
        SerialNumber = serial,
        TerminalId = terminal,
        State = state,
        CreatedUtc = Make.T0,
        CreatedBy = "t",
        ModifiedUtc = Make.T0,
    };

    private static MonitoredTerminal T(string id, string? serial = null, FleetVendor v = FleetVendor.Ncr) => new(id, 1, v, serial, "R");

    [Fact]
    public void Exact_serial_match_proposes_a_link()
    {
        var a = A("SN1");
        var r = AssetReconciler.Compare([a], [T("T1", "sn1")]);
        var link = Assert.Single(r.NewLinks);
        Assert.Equal(a.Id, link.AssetId);
        Assert.Equal("T1", link.TerminalId);
        Assert.True(r.Clean);
    }

    [Fact]
    public void Serial_must_match_the_same_vendor()
    {
        var r = AssetReconciler.Compare([A("SN1", FleetVendor.Oki)], [T("T1", "SN1", FleetVendor.Ncr)]);
        Assert.Empty(r.NewLinks);
        Assert.Contains(r.Findings, f => f.Issue == ReconciliationIssue.UnregisteredTerminal);
    }

    [Fact]
    public void Terminal_with_no_asset_is_unregistered()
    {
        var r = AssetReconciler.Compare([], [T("T9")]);
        Assert.Equal(ReconciliationIssue.UnregisteredTerminal, Assert.Single(r.Findings).Issue);
    }

    [Fact]
    public void Linked_asset_with_different_vendor_or_serial_is_a_finding_not_a_change()
    {
        var a = A("SN1", FleetVendor.Ncr, "T1", AssetState.Active);
        var r = AssetReconciler.Compare([a], [T("T1", "SN2", FleetVendor.Hyosung)]);
        Assert.Contains(r.Findings, f => f.Issue == ReconciliationIssue.VendorMismatch);
        Assert.Contains(r.Findings, f => f.Issue == ReconciliationIssue.SerialMismatch);
        Assert.Empty(r.NewLinks);
    }

    [Fact]
    public void Two_assets_claiming_one_terminal_is_ambiguous()
    {
        var r = AssetReconciler.Compare([A("SN1", terminal: "T1"), A("SN2", terminal: "T1")], [T("T1")]);
        Assert.Equal(ReconciliationIssue.Ambiguous, Assert.Single(r.Findings).Issue);
    }

    [Fact]
    public void Same_serial_on_two_unlinked_assets_is_ambiguous_and_proposes_nothing()
    {
        var r = AssetReconciler.Compare([A("SN1"), A("SN1")], [T("T1", "SN1")]);
        Assert.Empty(r.NewLinks);
        Assert.Equal(ReconciliationIssue.Ambiguous, Assert.Single(r.Findings).Issue);
    }

    [Fact]
    public void Active_asset_whose_terminal_is_silent_is_not_monitored()
    {
        var r = AssetReconciler.Compare([A("SN1", terminal: "T1", state: AssetState.Active)], []);
        Assert.Equal(ReconciliationIssue.NotMonitored, Assert.Single(r.Findings).Issue);
    }

    [Fact]
    public void In_stock_asset_without_a_monitored_terminal_is_fine()
    {
        Assert.True(AssetReconciler.Compare([A("SN1", terminal: "T1", state: AssetState.InStock)], []).Clean);
    }

    [Fact]
    public void Retired_or_lost_asset_that_is_still_reporting_is_flagged()
    {
        var r = AssetReconciler.Compare([A("SN1", terminal: "T1", state: AssetState.Decommissioned)], [T("T1")]);
        Assert.Equal(ReconciliationIssue.RetiredButReporting, Assert.Single(r.Findings).Issue);
    }

    [Fact]
    public void Ended_assets_are_ignored()
    {
        var r = AssetReconciler.Compare([A("SN1", terminal: "T1", state: AssetState.Disposed)], [T("T1")]);
        Assert.Equal(ReconciliationIssue.UnregisteredTerminal, Assert.Single(r.Findings).Issue);
        Assert.Equal(0, r.AssetsChecked);
    }

    [Fact]
    public async Task Applying_links_sets_terminals_once_and_leaves_doubtful_cases_alone()
    {
        var (s, _, _) = Make.Service();
        var a = await Make.Registered(s, "ATM-0001", "SN1");
        var assets = (await s.ListAsync(new AssetQuery(), FleetScope.All, CancellationToken.None)).Value!.Items;
        var report = AssetReconciler.Compare(assets, [T("T1", "SN1"), T("T2", "UNKNOWN")]);
        Assert.Equal(1, await s.ApplyLinksAsync(report, "reconciler", CancellationToken.None));
        Assert.Equal(0, await s.ApplyLinksAsync(report, "reconciler", CancellationToken.None));
        var after = (await s.GetAsync(a.Id, FleetScope.All, CancellationToken.None)).Value!;
        Assert.Equal("T1", after.TerminalId);
        Assert.Equal(AssetState.Ordered, after.State);
    }

    [Fact]
    public void Large_fleet_compares_in_one_pass()
    {
        var assets = Enumerable.Range(0, 100_000).Select(i => A("SN" + i, terminal: "T" + i, state: AssetState.Active)).ToList();
        var terms = Enumerable.Range(0, 100_000).Select(i => T("T" + i, "SN" + i)).ToList();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = AssetReconciler.Compare(assets, terms);
        sw.Stop();
        Assert.True(r.Clean);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
    }
}
