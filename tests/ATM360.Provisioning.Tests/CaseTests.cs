using Atm360.AssetManagement;

namespace Atm360.Provisioning.Tests;

public class CaseTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private sealed record Env(CaseService Svc, AssetService Assets, IAssetStore Store, Asset Asset);

    private static async Task<Env> Setup(AssetState state = AssetState.InStock, string? terminal = null, bool enabled = true)
    {
        var store = new InMemoryAssetStore();
        var fleet = new FleetManagementOptions { Enabled = true };
        var assets = new AssetService(store, fleet, TimeProvider.System);
        var a = new Asset { Id = Guid.NewGuid(), BankCode = "BANKA", RegionCode = "North", AssetTag = "ATM-0001", Vendor = FleetVendor.Ncr, Model = "M", SerialNumber = "SN1", TerminalId = terminal, CreatedUtc = T0, CreatedBy = "t", ModifiedUtc = T0, State = state };
        Assert.Equal(StoreOutcome.Ok, await store.AddAsync(a, new AssetStateChange(a.Id, null, state, T0, "t", null, null, null), Ct));
        return new Env(new CaseService(new InMemoryCaseStore(), assets, new ProvisioningOptions { Enabled = enabled }, TimeProvider.System), assets, store, a);
    }

    private static async Task<WorkflowCase> DoAllSteps(Env e, WorkflowCase c, string by = "tech")
    {
        foreach (var s in c.Steps)
        {
            var r = await e.Svc.CompleteStepAsync(c.Id, s.Key, "ok", c.Revision, by, FleetScope.All, Ct);
            Assert.True(r.Ok, s.Key + ": " + r.Message);
            c = r.Value!;
        }

        return c;
    }

    private static async Task<AssetState> StateOf(Env e) => (await e.Assets.GetAsync(e.Asset.Id, FleetScope.All, Ct)).Value!.State;

    [Fact]
    public async Task Off_by_default()
    {
        var e = await Setup(enabled: false);
        Assert.Equal(FleetError.Disabled, (await e.Svc.OpenAsync(CaseKind.Provisioning, e.Asset.Id, "new", "alice", FleetScope.All, Ct)).Error);
        Assert.False(new ProvisioningOptions().Enabled);
    }

    [Fact]
    public async Task Provisioning_moves_the_asset_and_needs_a_second_person_to_finish()
    {
        var e = await Setup(terminal: "ATM001");
        var c = (await e.Svc.OpenAsync(CaseKind.Provisioning, e.Asset.Id, "New site", "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(AssetState.Provisioning, await StateOf(e));
        Assert.Equal(6, c.Steps.Count);

        // Cannot finish with steps outstanding, nor by the opener.
        Assert.Equal(FleetError.NotAllowed, (await e.Svc.CompleteAsync(c.Id, c.Revision, "bob", FleetScope.All, Ct)).Error);
        c = await DoAllSteps(e, c);
        Assert.Equal(FleetError.NeedsApproval, (await e.Svc.CompleteAsync(c.Id, c.Revision, "Alice", FleetScope.All, Ct)).Error);
        var done = await e.Svc.CompleteAsync(c.Id, c.Revision, "bob", FleetScope.All, Ct);
        Assert.True(done.Ok, done.Message);
        Assert.Equal(CaseState.Completed, done.Value!.State);
        Assert.Equal("bob", done.Value.CompletedBy);
        Assert.Equal(AssetState.Active, await StateOf(e));
        var history = await e.Assets.StateHistoryAsync(e.Asset.Id, Ct);
        Assert.Contains(history, h => h.To == AssetState.Active && h.RequestedBy == "alice" && h.ApprovedBy == "bob" && h.ChangeRef == c.Id.ToString());
    }

    [Fact]
    public async Task The_terminal_link_step_is_checked_against_the_asset()
    {
        var e = await Setup();
        var c = (await e.Svc.OpenAsync(CaseKind.Provisioning, e.Asset.Id, "x", "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(FleetError.NotAllowed, (await e.Svc.CompleteStepAsync(c.Id, WorkflowTemplates.TerminalLinked, null, c.Revision, "tech", FleetScope.All, Ct)).Error);
        var cur = (await e.Assets.GetAsync(e.Asset.Id, FleetScope.All, Ct)).Value!;
        await e.Assets.LinkTerminalAsync(e.Asset.Id, "ATM001", 1, cur.Version, "tech", FleetScope.All, Ct);
        Assert.True((await e.Svc.CompleteStepAsync(c.Id, WorkflowTemplates.TerminalLinked, null, c.Revision, "tech", FleetScope.All, Ct)).Ok);
    }

    [Fact]
    public async Task Steps_are_validated_and_cannot_be_repeated_or_stale()
    {
        var e = await Setup();
        var c = (await e.Svc.OpenAsync(CaseKind.Provisioning, e.Asset.Id, "x", "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(FleetError.Invalid, (await e.Svc.CompleteStepAsync(c.Id, "Nope", null, c.Revision, "t", FleetScope.All, Ct)).Error);
        var one = (await e.Svc.CompleteStepAsync(c.Id, "SiteReady", null, c.Revision, "t", FleetScope.All, Ct)).Value!;
        Assert.Equal(FleetError.Duplicate, (await e.Svc.CompleteStepAsync(c.Id, "SiteReady", null, one.Revision, "t", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Conflict, (await e.Svc.CompleteStepAsync(c.Id, "HardwareVerified", null, c.Revision, "t", FleetScope.All, Ct)).Error);
    }

    [Fact]
    public async Task Only_one_active_case_per_asset_and_only_from_a_valid_state()
    {
        var e = await Setup();
        Assert.True((await e.Svc.OpenAsync(CaseKind.Provisioning, e.Asset.Id, "x", "alice", FleetScope.All, Ct)).Ok);
        Assert.Equal(FleetError.Duplicate, (await e.Svc.OpenAsync(CaseKind.Decommissioning, e.Asset.Id, "x", "alice", FleetScope.All, Ct)).Error);
        var ordered = await Setup(AssetState.Ordered);
        Assert.Equal(FleetError.NotAllowed, (await ordered.Svc.OpenAsync(CaseKind.Provisioning, ordered.Asset.Id, "x", "alice", FleetScope.All, Ct)).Error);
        var active = await Setup(AssetState.Active, "ATM001");
        Assert.Equal(FleetError.NotAllowed, (await active.Svc.OpenAsync(CaseKind.Provisioning, active.Asset.Id, "x", "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await active.Svc.OpenAsync(CaseKind.Decommissioning, active.Asset.Id, " ", "alice", FleetScope.All, Ct)).Error);
    }

    [Fact]
    public async Task Cancelling_provisioning_puts_the_asset_back_in_stock_and_frees_the_asset()
    {
        var e = await Setup();
        var c = (await e.Svc.OpenAsync(CaseKind.Provisioning, e.Asset.Id, "x", "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(FleetError.Invalid, (await e.Svc.CancelAsync(c.Id, " ", c.Revision, "alice", FleetScope.All, Ct)).Error);
        var r = await e.Svc.CancelAsync(c.Id, "Site not ready", c.Revision, "alice", FleetScope.All, Ct);
        Assert.Equal(CaseState.Cancelled, r.Value!.State);
        Assert.Equal(AssetState.InStock, await StateOf(e));
        Assert.True((await e.Svc.OpenAsync(CaseKind.Provisioning, e.Asset.Id, "again", "alice", FleetScope.All, Ct)).Ok);
    }

    [Fact]
    public async Task Decommissioning_needs_a_second_person_at_each_gate_and_follows_the_asset_lifecycle()
    {
        var e = await Setup(AssetState.Active, "ATM001");
        var c = (await e.Svc.OpenAsync(CaseKind.Decommissioning, e.Asset.Id, "End of lease", "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(AssetState.Active, await StateOf(e));   // nothing moves until a second person approves

        Assert.Equal(FleetError.NotAllowed, (await e.Svc.CompleteStepAsync(c.Id, "VendorNotified", null, c.Revision, "tech", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.NeedsApproval, (await e.Svc.ApproveAsync(c.Id, c.Revision, "ALICE", FleetScope.All, Ct)).Error);
        var approved = (await e.Svc.ApproveAsync(c.Id, c.Revision, "bob", FleetScope.All, Ct)).Value!;
        Assert.Equal(CaseState.Approved, approved.State);
        Assert.Equal(AssetState.Decommissioning, await StateOf(e));

        Assert.Equal(FleetError.NotAllowed, (await e.Svc.CancelAsync(c.Id, "changed mind", approved.Revision, "alice", FleetScope.All, Ct)).Error);
        var worked = await DoAllSteps(e, approved);
        Assert.Equal(FleetError.NeedsApproval, (await e.Svc.CompleteAsync(c.Id, worked.Revision, "alice", FleetScope.All, Ct)).Error);
        var done = (await e.Svc.CompleteAsync(c.Id, worked.Revision, "carol", FleetScope.All, Ct)).Value!;
        Assert.Equal(AssetState.Decommissioned, await StateOf(e));

        Assert.Equal(FleetError.NeedsApproval, (await e.Svc.DisposeAsync(c.Id, done.Revision, "alice", FleetScope.All, Ct)).Error);
        var disposed = (await e.Svc.DisposeAsync(c.Id, done.Revision, "dave", FleetScope.All, Ct)).Value!;
        Assert.Equal("dave", disposed.DisposedBy);
        Assert.Equal(AssetState.Disposed, await StateOf(e));
        Assert.Equal(FleetError.NotAllowed, (await e.Svc.DisposeAsync(c.Id, disposed.Revision, "erin", FleetScope.All, Ct)).Error);

        var history = await e.Assets.StateHistoryAsync(e.Asset.Id, Ct);
        Assert.Contains(history, h => h.To == AssetState.Decommissioning && h.RequestedBy == "alice" && h.ApprovedBy == "bob");
        Assert.Contains(history, h => h.To == AssetState.Decommissioned && h.ApprovedBy == "carol");
        Assert.Contains(history, h => h.To == AssetState.Disposed && h.ApprovedBy == "dave");
        var events = (await e.Svc.EventsAsync(c.Id, FleetScope.All, Ct)).Value!;
        Assert.Equal(new[] { "Opened", "Approved", "StepDone", "StepDone", "StepDone", "StepDone", "StepDone", "StepDone", "Completed", "Disposed" }, events.Select(x => x.Action).ToArray());
    }

    [Fact]
    public async Task A_decommissioning_request_can_be_cancelled_before_approval()
    {
        var e = await Setup(AssetState.InStock);
        var c = (await e.Svc.OpenAsync(CaseKind.Decommissioning, e.Asset.Id, "x", "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(CaseState.Cancelled, (await e.Svc.CancelAsync(c.Id, "no longer needed", c.Revision, "alice", FleetScope.All, Ct)).Value!.State);
        Assert.Equal(AssetState.InStock, await StateOf(e));
    }

    [Fact]
    public async Task A_retry_after_a_lost_case_write_does_not_fail_because_the_asset_already_moved()
    {
        var e = await Setup(AssetState.Active, "ATM001");
        var c = (await e.Svc.OpenAsync(CaseKind.Decommissioning, e.Asset.Id, "x", "alice", FleetScope.All, Ct)).Value!;
        // Simulate: the asset moved but the case write was lost.
        var cur = (await e.Assets.GetAsync(e.Asset.Id, FleetScope.All, Ct)).Value!;
        await e.Assets.ChangeStateAsync(e.Asset.Id, AssetState.Decommissioning, cur.Version, "alice", "bob", "x", null, FleetScope.All, Ct);
        Assert.True((await e.Svc.ApproveAsync(c.Id, c.Revision, "bob", FleetScope.All, Ct)).Ok);
    }

    [Fact]
    public async Task Scope_hides_cases_and_blocks_opening()
    {
        var e = await Setup();
        var other = new FleetScope(Banks: new HashSet<string> { "BANKB" });
        Assert.Equal(FleetError.NotFound, (await e.Svc.OpenAsync(CaseKind.Provisioning, e.Asset.Id, "x", "alice", other, Ct)).Error);
        var c = (await e.Svc.OpenAsync(CaseKind.Provisioning, e.Asset.Id, "x", "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(FleetError.NotFound, (await e.Svc.GetAsync(c.Id, other, Ct)).Error);
        Assert.Equal(FleetError.NotFound, (await e.Svc.CompleteStepAsync(c.Id, "SiteReady", null, c.Revision, "t", other, Ct)).Error);
        Assert.Empty((await e.Svc.ListAsync(new CaseQuery(), other, Ct)).Items);
        Assert.Single((await e.Svc.ListAsync(new CaseQuery { Kind = CaseKind.Provisioning, State = CaseState.Open }, FleetScope.All, Ct)).Items);
    }
}
