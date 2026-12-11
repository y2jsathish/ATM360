using Atm360.AssetManagement;

namespace Atm360.Inventory.Tests;

public class InventoryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly Guid AssetId = Guid.NewGuid();

    private static ReportedComponent C(string name, string? serial, string? fw, ComponentClass cls = ComponentClass.ReceiptPrinter) => new(cls, name, "Maker", "M1", serial, fw);

    private static InventoryReport R(double hours, ReportedComponent[]? hw = null, ReportedSoftware[]? sw = null) => new(AssetId, T0.AddHours(hours), hw ?? [], sw ?? []);

    private static InventoryDiff First(InventoryReport r) => InventoryDiffer.Apply([], [], r);

    [Fact]
    public void First_report_adds_everything()
    {
        var d = First(R(0, [C("PTR1", "S1", "1.0")], [new(SoftwareKind.Bios, "BIOS", "2.1")]));
        Assert.Single(d.Hardware);
        Assert.Single(d.Software);
        Assert.Equal(2, d.Changes.Count);
        Assert.Contains(d.Changes, c => c.Type == InventoryChangeType.ComponentAdded);
        Assert.Contains(d.Changes, c => c.Type == InventoryChangeType.SoftwareAdded);
    }

    [Fact]
    public void Same_report_again_changes_nothing_but_last_seen()
    {
        var d1 = First(R(0, [C("PTR1", "S1", "1.0")]));
        var d2 = InventoryDiffer.Apply(d1.Hardware, d1.Software, R(1, [C("PTR1", "S1", "1.0")]));
        Assert.Empty(d2.Changes);
        Assert.Equal(T0.AddHours(1), d2.Hardware[0].LastSeenUtc);
        Assert.Equal(T0, d2.Hardware[0].FirstSeenUtc);
    }

    [Fact]
    public void Serial_and_firmware_changes_are_logged_with_old_and_new()
    {
        var d1 = First(R(0, [C("PTR1", "S1", "1.0")]));
        var d2 = InventoryDiffer.Apply(d1.Hardware, d1.Software, R(1, [C("PTR1", "S2", "1.1")]));
        var serial = Assert.Single(d2.Changes, c => c.Type == InventoryChangeType.SerialChanged);
        Assert.Equal(("S1", "S2"), (serial.OldValue, serial.NewValue));
        var fw = Assert.Single(d2.Changes, c => c.Type == InventoryChangeType.FirmwareChanged);
        Assert.Equal(("1.0", "1.1"), (fw.OldValue, fw.NewValue));
    }

    [Fact]
    public void Missing_value_in_a_report_is_not_a_change()
    {
        var d1 = First(R(0, [C("PTR1", "S1", "1.0")]));
        var d2 = InventoryDiffer.Apply(d1.Hardware, d1.Software, R(1, [C("PTR1", null, " ")]));
        Assert.Empty(d2.Changes);
        Assert.Equal("S1", d2.Hardware[0].SerialNumber);
        Assert.Equal("1.0", d2.Hardware[0].FirmwareVersion);
    }

    [Fact]
    public void Component_that_disappears_is_marked_removed_and_kept_and_can_return()
    {
        var d1 = First(R(0, [C("PTR1", "S1", "1.0")]));
        var d2 = InventoryDiffer.Apply(d1.Hardware, d1.Software, R(1));
        Assert.Equal(InventoryChangeType.ComponentRemoved, Assert.Single(d2.Changes).Type);
        Assert.False(d2.Hardware[0].IsCurrent);
        var d3 = InventoryDiffer.Apply(d2.Hardware, d2.Software, R(2, [C("PTR1", "S1", "1.0")]));
        Assert.Equal(InventoryChangeType.ComponentAdded, Assert.Single(d3.Changes).Type);
        Assert.True(d3.Hardware[0].IsCurrent);
    }

    [Fact]
    public void Software_version_change_and_removal_are_logged()
    {
        var d1 = First(R(0, sw: [new(SoftwareKind.XfsManager, "XFS Manager", "3.30"), new(SoftwareKind.Other, "Tool", "1")]));
        var d2 = InventoryDiffer.Apply(d1.Hardware, d1.Software, R(1, sw: [new(SoftwareKind.XfsManager, "xfs manager", "3.40")]));
        Assert.Contains(d2.Changes, c => c.Type == InventoryChangeType.VersionChanged && c.OldValue == "3.30" && c.NewValue == "3.40");
        Assert.Contains(d2.Changes, c => c.Type == InventoryChangeType.SoftwareRemoved);
        Assert.Equal(2, d2.Software.Count);
    }

    [Fact]
    public void Older_report_than_stored_data_is_ignored()
    {
        var d1 = First(R(5, [C("PTR1", "S1", "1.0")]));
        var d2 = InventoryDiffer.Apply(d1.Hardware, d1.Software, R(1, [C("PTR1", "OTHER", "9")]));
        Assert.Empty(d2.Changes);
        Assert.Same(d1.Hardware, d2.Hardware);
    }

    [Fact]
    public void Duplicate_names_in_one_report_keep_the_first()
    {
        var d = First(R(0, [C("PTR1", "S1", "1"), C("ptr1", "S2", "2")]));
        Assert.Equal("S1", Assert.Single(d.Hardware).SerialNumber);
    }

    [Theory]
    [InlineData("1.2.3", "1.2.10", -1)]
    [InlineData("V1.02.B3", "1.2.3", 0)]
    [InlineData("12.0.90.2097", "12.0.90", 1)]
    [InlineData("2", "10", -1)]
    public void Versions_compare_as_numbers(string a, string b, int sign)
    {
        Assert.Equal(sign, Math.Sign(InventorySummary.CompareVersions(a, b)));
    }

    [Fact]
    public void Version_summary_counts_percentages_and_finds_assets_behind_the_minimum()
    {
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToList();
        string[] versions = ["1.9", "1.10", "1.10", "1.2"];
        var rows = ids.Select((id, i) => new SoftwareRecord(id, SoftwareKind.Agent, "ATM360 Agent", versions[i], T0, T0, null)).ToList();
        var s = InventorySummary.Versions(rows, SoftwareKind.Agent, "atm360 agent", "1.9");
        Assert.Equal(4, s.Total);
        Assert.Equal("1.10", s.Versions[0].Version);
        Assert.Equal(50.0, s.Versions[0].Percent);
        Assert.Equal(new[] { ids[3] }, s.BehindMinimum);
    }

    [Fact]
    public void Firmware_groups_ignore_removed_components()
    {
        HardwareComponentRecord H(string fw, DateTimeOffset? removed = null) => new(Guid.NewGuid(), ComponentClass.ReceiptPrinter, "P", "Maker", "M1", "S", fw, T0, T0, removed);
        var g = InventorySummary.Firmware([H("1.0"), H("1.0"), H("2.0"), H("0.5", T0)]);
        Assert.Equal(2, g.Count);
        Assert.Equal(2, g.Single(x => x.FirmwareVersion == "1.0").Components);
    }

    [Fact]
    public void Report_builder_skips_blank_versions()
    {
        var r = ReportBuilder.Build(AssetId, T0, [], "Windows 10 IoT", "AMI", "2.1", null, " ", "1.2.0");
        Assert.Equal(new[] { SoftwareKind.OperatingSystem, SoftwareKind.Bios, SoftwareKind.Agent }, r.Software.Select(s => s.Kind).ToArray());
    }

    private sealed class ListSource(List<InventoryReport> all) : IInventorySource
    {
        public Task<(IReadOnlyList<InventoryReport> Reports, long LastSeq)> NextBatchAsync(long afterSeq, int take, CancellationToken ct)
        {
            IReadOnlyList<InventoryReport> page = [.. all.Skip((int)afterSeq).Take(take)];
            return Task.FromResult((page, afterSeq + page.Count));
        }
    }

    [Fact]
    public async Task Service_ingests_for_live_assets_only_and_pages_through_a_source()
    {
        var assets = new InMemoryAssetStore();
        var svc = new AssetService(assets, new FleetManagementOptions { Enabled = true }, TimeProvider.System);
        var live = (await svc.RegisterAsync(new RegisterAssetRequest { BankCode = "B", RegionCode = "R", AssetTag = "ATM-0001", Vendor = FleetVendor.Ncr, Model = "M", SerialNumber = "S1" }, "a", FleetScope.All, CancellationToken.None)).Value!;
        var inv = new InventoryService(new InMemoryInventoryStore(), assets);
        var reports = new List<InventoryReport> { new(live.Id, T0, [C("P", "S", "1")], []), new(Guid.NewGuid(), T0, [C("P", "S", "1")], []) };
        var (last, applied) = await inv.SyncBatchAsync(new ListSource(reports), 0, 10, CancellationToken.None);
        Assert.Equal(2, last);
        Assert.Equal(1, applied);
        Assert.Single(await inv.HardwareAsync(live.Id, CancellationToken.None));
        Assert.Single(await inv.ChangesAsync(live.Id, 10, CancellationToken.None));
    }

    [Fact]
    public async Task Summaries_respect_scope()
    {
        var assets = new InMemoryAssetStore();
        var svc = new AssetService(assets, new FleetManagementOptions { Enabled = true }, TimeProvider.System);
        var a = (await svc.RegisterAsync(new RegisterAssetRequest { BankCode = "B", RegionCode = "North", AssetTag = "ATM-0001", Vendor = FleetVendor.Ncr, Model = "M", SerialNumber = "S1" }, "a", FleetScope.All, CancellationToken.None)).Value!;
        var b = (await svc.RegisterAsync(new RegisterAssetRequest { BankCode = "B", RegionCode = "South", AssetTag = "ATM-0002", Vendor = FleetVendor.Ncr, Model = "M", SerialNumber = "S2" }, "a", FleetScope.All, CancellationToken.None)).Value!;
        var inv = new InventoryService(new InMemoryInventoryStore(), assets);
        foreach (var x in new[] { a, b })
        {
            await inv.IngestAsync(new InventoryReport(x.Id, T0, [], [new(SoftwareKind.Agent, "ATM360 Agent", "1.0")]), CancellationToken.None);
        }

        var north = new FleetScope(Regions: new HashSet<string> { "North" });
        Assert.Equal(1, (await inv.VersionsAsync(north, new AssetQuery(), SoftwareKind.Agent, "ATM360 Agent", null, CancellationToken.None)).Total);
        Assert.Equal(2, (await inv.VersionsAsync(FleetScope.All, new AssetQuery(), SoftwareKind.Agent, "ATM360 Agent", null, CancellationToken.None)).Total);
    }

    [Fact]
    public void Options_validate()
    {
        Assert.Empty(new InventoryOptions().Validate());
        Assert.False(new InventoryOptions().Enabled);
        Assert.NotEmpty(new InventoryOptions { BatchSize = 0 }.Validate());
        Assert.NotEmpty(new InventoryOptions { Interval = TimeSpan.FromSeconds(5) }.Validate());
    }
}
