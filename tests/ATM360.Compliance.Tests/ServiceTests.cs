using Atm360.AssetManagement;
using Atm360.Inventory;

namespace Atm360.Compliance.Tests;

public class ServiceTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan t) => _now += t;
    }

    private sealed record Env(ComplianceService Svc, VendorService Vendors, InventoryService Inventory, AssetService Assets, IAssetStore Store, Clock Clock, ComplianceOptions Options);

    private static async Task<(Env Env, Asset A, Asset B)> Setup(bool enabled = true)
    {
        var clock = new Clock(T0);
        var options = new ComplianceOptions { Enabled = enabled };
        var store = new InMemoryAssetStore();
        var assets = new AssetService(store, new FleetManagementOptions { Enabled = true }, clock);
        var inventory = new InventoryService(new InMemoryInventoryStore(), store);
        var vendors = new VendorService(new InMemoryVendorStore(), options, clock);
        var source = new FleetComplianceSource(assets, inventory, null, null, null, new InMemoryVendorStore(), clock);
        var svc = new ComplianceService(new InMemoryComplianceStore(), source, assets, options, clock);
        var a = await Add(store, "BANKA", "ATM001", "TAG-A001", "SelfServ 84");
        var b = await Add(store, "BANKB", null, "TAG-B001", "SelfServ 84");
        return (new Env(svc, vendors, inventory, assets, store, clock, options), a, b);
    }

    private static async Task<Asset> Add(IAssetStore store, string bank, string? terminal, string tag, string model)
    {
        var a = new Asset { Id = Guid.NewGuid(), BankCode = bank, RegionCode = "North", AssetTag = tag, Vendor = FleetVendor.Ncr, Model = model, SerialNumber = "SN" + tag, TerminalId = terminal, State = AssetState.Active, CreatedUtc = T0, CreatedBy = "t", ModifiedUtc = T0 };
        Assert.Equal(StoreOutcome.Ok, await store.AddAsync(a, new AssetStateChange(a.Id, null, AssetState.Active, T0, "t", null, null, null), Ct));
        return a;
    }

    [Fact]
    public async Task The_source_and_service_judge_real_assets_and_report_what_was_not_assessed()
    {
        var (e, a, b) = await Setup();
        await e.Inventory.IngestAsync(new InventoryReport(a.Id, T0, [], [new ReportedSoftware(SoftwareKind.Bios, "BIOS", "1")]), Ct);
        var report = await e.Svc.EvaluateAsync(FleetScope.All, null, null, null, null, Ct);
        Assert.Equal(2, report.AssetsChecked);
        Assert.False(report.Controls.Single(c => c.Control.Id == ComplianceEngine.BaselineDrift).Assessed);
        Assert.False(report.Controls.Single(c => c.Control.Id == ComplianceEngine.Certificates).Assessed);
        Assert.True(report.Controls.Single(c => c.Control.Id == ComplianceEngine.InventoryFresh).Assessed);
        Assert.Contains(report.Findings, f => f.AssetId == b.Id && f.ControlId == ComplianceEngine.Linked);
        Assert.Contains(report.Findings, f => f.AssetId == b.Id && f.ControlId == ComplianceEngine.InventoryFresh);
        Assert.DoesNotContain(report.Findings, f => f.AssetId == a.Id);
        Assert.True(report.ScoreByBank["BANKA"] > report.ScoreByBank["BANKB"]);
    }

    [Fact]
    public async Task Scope_limits_the_assets_evaluated_and_one_asset_can_be_looked_up()
    {
        var (e, a, b) = await Setup();
        var bankA = new FleetScope(Banks: new HashSet<string> { "BANKA" });
        Assert.Equal(1, (await e.Svc.EvaluateAsync(bankA, null, null, null, null, Ct)).AssetsChecked);
        Assert.Equal(FleetError.NotFound, (await e.Svc.AssetAsync(b.Id, bankA, Ct)).Error);
        var one = await e.Svc.AssetAsync(b.Id, FleetScope.All, Ct);
        Assert.Contains(one.Value.Findings, f => f.ControlId == ComplianceEngine.Linked);
    }

    [Fact]
    public async Task An_exception_needs_a_second_person_and_then_waives_the_failure()
    {
        var (e, _, b) = await Setup();
        var ex = (await e.Svc.RequestExceptionAsync("asset-001", b.Id, "Awaiting terminal id", T0.AddDays(30), "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(ComplianceEngine.Linked, ex.ControlId);
        Assert.Equal(FleetError.Duplicate, (await e.Svc.RequestExceptionAsync(ComplianceEngine.Linked, b.Id, "again", T0.AddDays(30), "alice", FleetScope.All, Ct)).Error);
        Assert.Contains((await e.Svc.EvaluateAsync(FleetScope.All, null, null, null, null, Ct)).Findings, f => f.ControlId == ComplianceEngine.Linked);   // pending does not waive

        Assert.Equal(FleetError.NeedsApproval, (await e.Svc.DecideExceptionAsync(ex.Id, true, null, ex.Revision, "ALICE", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await e.Svc.DecideExceptionAsync(ex.Id, false, null, ex.Revision, "bob", FleetScope.All, Ct)).Error);   // a rejection needs a note
        Assert.Equal(FleetError.Conflict, (await e.Svc.DecideExceptionAsync(ex.Id, true, null, 9, "bob", FleetScope.All, Ct)).Error);
        var approved = (await e.Svc.DecideExceptionAsync(ex.Id, true, null, ex.Revision, "bob", FleetScope.All, Ct)).Value!;
        Assert.Equal(ExceptionState.Approved, approved.State);

        var report = await e.Svc.EvaluateAsync(FleetScope.All, null, null, null, null, Ct);
        Assert.DoesNotContain(report.Findings, f => f.ControlId == ComplianceEngine.Linked);
        Assert.Equal(1, report.Controls.Single(c => c.Control.Id == ComplianceEngine.Linked).Waived);
        Assert.Contains((await e.Svc.AssetAsync(b.Id, FleetScope.All, Ct)).Value.Waived, f => f.ControlId == ComplianceEngine.Linked);

        e.Clock.Advance(TimeSpan.FromDays(31));   // expired
        Assert.Contains((await e.Svc.EvaluateAsync(FleetScope.All, null, null, null, null, Ct)).Findings, f => f.ControlId == ComplianceEngine.Linked);
        Assert.Equal(FleetError.NotAllowed, (await e.Svc.DecideExceptionAsync(ex.Id, true, null, approved.Revision, "carol", FleetScope.All, Ct)).Error);   // already decided
    }

    [Fact]
    public async Task Exception_requests_are_validated_and_scoped_and_can_be_revoked()
    {
        var (e, a, b) = await Setup();
        Assert.Equal(FleetError.Invalid, (await e.Svc.RequestExceptionAsync("NOPE", b.Id, "r", T0.AddDays(5), "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await e.Svc.RequestExceptionAsync(ComplianceEngine.Linked, b.Id, " ", T0.AddDays(5), "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await e.Svc.RequestExceptionAsync(ComplianceEngine.Linked, b.Id, "r", T0.AddDays(-1), "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await e.Svc.RequestExceptionAsync(ComplianceEngine.Linked, b.Id, "r", T0.AddDays(400), "alice", FleetScope.All, Ct)).Error);
        var bankA = new FleetScope(Banks: new HashSet<string> { "BANKA" });
        Assert.Equal(FleetError.NotFound, (await e.Svc.RequestExceptionAsync(ComplianceEngine.Linked, b.Id, "r", T0.AddDays(5), "alice", bankA, Ct)).Error);

        var ex = (await e.Svc.RequestExceptionAsync(ComplianceEngine.Warranty, a.Id, "r", T0.AddDays(5), "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(FleetError.NotFound, (await e.Svc.GetExceptionAsync(ex.Id, new FleetScope(Banks: new HashSet<string> { "BANKB" }), Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await e.Svc.RevokeExceptionAsync(ex.Id, " ", ex.Revision, "bob", FleetScope.All, Ct)).Error);
        var revoked = (await e.Svc.RevokeExceptionAsync(ex.Id, "no longer needed", ex.Revision, "bob", FleetScope.All, Ct)).Value!;
        Assert.Equal(ExceptionState.Revoked, revoked.State);
        Assert.Equal(FleetError.NotAllowed, (await e.Svc.RevokeExceptionAsync(ex.Id, "again", revoked.Revision, "bob", FleetScope.All, Ct)).Error);
        Assert.True((await e.Svc.RequestExceptionAsync(ComplianceEngine.Warranty, a.Id, "again", T0.AddDays(5), "alice", FleetScope.All, Ct)).Ok);   // a closed one does not block a new request
        Assert.Single((await e.Svc.ExceptionsAsync(new ExceptionQuery { State = ExceptionState.Revoked }, FleetScope.All, Ct)).Items);
    }

    [Fact]
    public async Task Snapshots_are_saved_per_bank_and_respect_scope()
    {
        var (e, _, _) = await Setup();
        var taken = await e.Svc.TakeSnapshotsAsync("job", FleetScope.All, Ct);
        Assert.Equal(new[] { "BANKA", "BANKB" }, taken.Select(s => s.BankCode!).Order().ToArray());
        Assert.All(taken, s => Assert.Equal(1, s.AssetsChecked));
        Assert.Equal(2, (await e.Svc.SnapshotsAsync(null, 10, FleetScope.All, Ct)).Count);
        var bankA = new FleetScope(Banks: new HashSet<string> { "BANKA" });
        Assert.Equal("BANKA", Assert.Single(await e.Svc.SnapshotsAsync(null, 10, bankA, Ct)).BankCode);
        Assert.Empty(await e.Svc.SnapshotsAsync("BANKB", 10, bankA, Ct));
        Assert.Single(await e.Svc.TakeSnapshotsAsync("alice", bankA, Ct));
    }

    [Fact]
    public async Task Off_by_default()
    {
        var (e, a, _) = await Setup(enabled: false);
        Assert.Equal(FleetError.Disabled, (await e.Svc.RequestExceptionAsync(ComplianceEngine.Linked, a.Id, "r", T0.AddDays(5), "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Disabled, (await e.Vendors.AddContractAsync(FleetVendor.Ncr, "BANKA", "C1", null, T0, T0.AddDays(5), "alice", FleetScope.All, Ct)).Error);
    }
}
