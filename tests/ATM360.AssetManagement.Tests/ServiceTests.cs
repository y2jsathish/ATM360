namespace Atm360.AssetManagement.Tests;

public class ServiceTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task Disabled_by_default_refuses_registration()
    {
        var (s, _, _) = Make.Service(enabled: false);
        var r = await s.RegisterAsync(Make.Request(), "alice", FleetScope.All, Ct);
        Assert.Equal(FleetError.Disabled, r.Error);
        Assert.False(new FleetManagementOptions().Enabled);
    }

    [Fact]
    public async Task Register_normalises_and_writes_the_first_history_row()
    {
        var (s, _, _) = Make.Service();
        var a = await Make.Registered(s, tag: " atm-0001 ", serial: " sn0001 ", bank: "banka");
        Assert.Equal("ATM-0001", a.AssetTag);
        Assert.Equal("SN0001", a.SerialNumber);
        Assert.Equal("BANKA", a.BankCode);
        Assert.Equal(AssetState.Ordered, a.State);
        var h = await s.StateHistoryAsync(a.Id, Ct);
        var row = Assert.Single(h);
        Assert.Null(row.From);
        Assert.Equal(AssetState.Ordered, row.To);
    }

    [Theory]
    [InlineData("", "SN1")]
    [InlineData("ATM-1", "")]
    [InlineData("a", "SN1")]
    [InlineData("ATM 1", "SN1")]
    [InlineData("ATM-1", "SN\u0007")]
    public async Task Bad_input_is_refused(string tag, string serial)
    {
        var (s, _, _) = Make.Service();
        var r = await s.RegisterAsync(Make.Request(tag, serial), "alice", FleetScope.All, Ct);
        Assert.Equal(FleetError.Invalid, r.Error);
    }

    [Fact]
    public async Task Unknown_vendor_is_refused()
    {
        var (s, _, _) = Make.Service();
        var r = await s.RegisterAsync(Make.Request(vendor: FleetVendor.Unknown), "alice", FleetScope.All, Ct);
        Assert.Equal(FleetError.Invalid, r.Error);
    }

    [Fact]
    public async Task Duplicate_serial_for_the_same_vendor_is_refused_but_another_vendor_is_fine()
    {
        var (s, _, _) = Make.Service();
        await Make.Registered(s, "ATM-0001", "SN1", FleetVendor.Ncr);
        var dup = await s.RegisterAsync(Make.Request("ATM-0002", "sn1", FleetVendor.Ncr), "alice", FleetScope.All, Ct);
        Assert.Equal(FleetError.Duplicate, dup.Error);
        var other = await s.RegisterAsync(Make.Request("ATM-0003", "SN1", FleetVendor.Oki), "alice", FleetScope.All, Ct);
        Assert.True(other.Ok);
    }

    [Fact]
    public async Task Duplicate_tag_is_per_bank()
    {
        var (s, _, _) = Make.Service();
        await Make.Registered(s, "ATM-0001", "SN1", bank: "BANKA");
        Assert.Equal(FleetError.Duplicate, (await s.RegisterAsync(Make.Request("ATM-0001", "SN2", bank: "BANKA"), "alice", FleetScope.All, Ct)).Error);
        Assert.True((await s.RegisterAsync(Make.Request("ATM-0001", "SN3", bank: "BANKB"), "alice", FleetScope.All, Ct)).Ok);
    }

    [Fact]
    public async Task A_disposed_assets_serial_can_be_registered_again()
    {
        var (s, _, _) = Make.Service();
        var a = await Make.Registered(s, "ATM-0001", "SN1");
        await Make.MoveTo(s, a, AssetState.Received, AssetState.InStock, AssetState.Decommissioning, AssetState.Decommissioned, AssetState.Disposed);
        var again = await s.RegisterAsync(Make.Request("ATM-0001", "SN1"), "alice", FleetScope.All, Ct);
        Assert.True(again.Ok, again.Message);
    }

    [Fact]
    public async Task Out_of_scope_assets_look_missing_and_cannot_be_created()
    {
        var (s, _, _) = Make.Service();
        var a = await Make.Registered(s, bank: "BANKA", region: "North");
        var other = new FleetScope(Banks: new HashSet<string> { "BANKB" });
        Assert.Equal(FleetError.NotFound, (await s.GetAsync(a.Id, other, Ct)).Error);
        Assert.Equal(FleetError.NotFound, (await s.ChangeStateAsync(a.Id, AssetState.Received, a.Version, "x", null, null, null, other, Ct)).Error);
        Assert.Equal(FleetError.NotAllowed, (await s.RegisterAsync(Make.Request("ATM-0009", "SN9", bank: "BANKA"), "alice", other, Ct)).Error);
        Assert.Empty((await s.ListAsync(new AssetQuery(), other, Ct)).Value!.Items);
    }

    [Fact]
    public async Task Update_records_each_changed_field_and_bumps_the_version()
    {
        var (s, _, clock) = Make.Service();
        var a = await Make.Registered(s);
        clock.Advance(TimeSpan.FromMinutes(5));
        var u = await s.UpdateAsync(a.Id, new UpdateAssetRequest { ExpectedVersion = a.Version, Notes = "Lobby unit", Model = "SelfServ 87" }, "carol", FleetScope.All, Ct);
        Assert.True(u.Ok, u.Message);
        Assert.Equal(a.Version + 1, u.Value!.Version);
        Assert.Equal("SelfServ 87", u.Value.Model);
        var fields = (await s.FieldHistoryAsync(a.Id, Ct)).Select(c => c.Field).OrderBy(x => x).ToList();
        Assert.Equal(new[] { "Model", "Notes" }, fields);
    }

    [Fact]
    public async Task Update_with_a_stale_version_is_a_conflict()
    {
        var (s, _, _) = Make.Service();
        var a = await Make.Registered(s);
        Assert.True((await s.UpdateAsync(a.Id, new UpdateAssetRequest { ExpectedVersion = a.Version, Notes = "one" }, "c", FleetScope.All, Ct)).Ok);
        var stale = await s.UpdateAsync(a.Id, new UpdateAssetRequest { ExpectedVersion = a.Version, Notes = "two" }, "d", FleetScope.All, Ct);
        Assert.Equal(FleetError.Conflict, stale.Error);
    }

    [Fact]
    public async Task Update_cannot_move_an_asset_into_a_region_the_caller_cannot_see()
    {
        var (s, _, _) = Make.Service();
        var a = await Make.Registered(s, region: "North");
        var scope = new FleetScope(Regions: new HashSet<string> { "North" });
        var r = await s.UpdateAsync(a.Id, new UpdateAssetRequest { ExpectedVersion = a.Version, RegionCode = "South" }, "c", scope, Ct);
        Assert.Equal(FleetError.NotAllowed, r.Error);
    }

    [Fact]
    public async Task State_change_follows_the_table_and_writes_history()
    {
        var (s, _, _) = Make.Service();
        var a = await Make.Registered(s);
        var bad = await s.ChangeStateAsync(a.Id, AssetState.Active, a.Version, "alice", null, null, null, FleetScope.All, Ct);
        Assert.Equal(FleetError.NotAllowed, bad.Error);
        var ok = await s.ChangeStateAsync(a.Id, AssetState.Received, a.Version, "alice", null, null, "PO-1", FleetScope.All, Ct);
        Assert.True(ok.Ok);
        Assert.NotNull(ok.Value!.ReceivedUtc);
        var h = await s.StateHistoryAsync(a.Id, Ct);
        Assert.Equal(2, h.Count);
        Assert.Equal("PO-1", h[1].ChangeRef);
    }

    [Theory]
    [InlineData(AssetState.Decommissioning)]
    public async Task Retiring_needs_a_different_approver_and_a_reason(AssetState to)
    {
        var (s, _, _) = Make.Service();
        var a = await Make.MoveTo(s, await Make.Registered(s), AssetState.Received, AssetState.InStock);
        Assert.Equal(FleetError.NeedsApproval, (await s.ChangeStateAsync(a.Id, to, a.Version, "alice", null, "end of life", null, FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.NeedsApproval, (await s.ChangeStateAsync(a.Id, to, a.Version, "alice", "ALICE", "end of life", null, FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await s.ChangeStateAsync(a.Id, to, a.Version, "alice", "bob", " ", null, FleetScope.All, Ct)).Error);
        var ok = await s.ChangeStateAsync(a.Id, to, a.Version, "alice", "bob", "end of life", "CHG-7", FleetScope.All, Ct);
        Assert.True(ok.Ok, ok.Message);
        var last = (await s.StateHistoryAsync(a.Id, Ct)).Last();
        Assert.Equal("bob", last.ApprovedBy);
    }

    [Fact]
    public async Task Active_needs_a_terminal_id()
    {
        var (s, _, _) = Make.Service();
        var a = await Make.MoveTo(s, await Make.Registered(s), AssetState.Received, AssetState.InStock, AssetState.Provisioning);
        var r = await s.ChangeStateAsync(a.Id, AssetState.Active, a.Version, "alice", null, null, null, FleetScope.All, Ct);
        Assert.Equal(FleetError.NotAllowed, r.Error);
        var linked = await s.LinkTerminalAsync(a.Id, "T-100", 7, a.Version, "alice", FleetScope.All, Ct);
        Assert.True(linked.Ok);
        var active = await s.ChangeStateAsync(a.Id, AssetState.Active, linked.Value!.Version, "alice", null, null, null, FleetScope.All, Ct);
        Assert.True(active.Ok);
        Assert.NotNull(active.Value!.CommissionedUtc);
    }

    [Fact]
    public async Task One_terminal_cannot_belong_to_two_assets()
    {
        var (s, _, _) = Make.Service();
        var a = await Make.Registered(s, "ATM-0001", "SN1");
        var b = await Make.Registered(s, "ATM-0002", "SN2");
        Assert.True((await s.LinkTerminalAsync(a.Id, "T-1", 1, a.Version, "x", FleetScope.All, Ct)).Ok);
        var dup = await s.LinkTerminalAsync(b.Id, "t-1", 2, b.Version, "x", FleetScope.All, Ct);
        Assert.Equal(FleetError.Duplicate, dup.Error);
    }

    [Fact]
    public async Task Ended_assets_cannot_be_edited_or_linked()
    {
        var (s, _, _) = Make.Service();
        var a = await Make.MoveTo(s, await Make.Registered(s), AssetState.Cancelled);
        Assert.Equal(FleetError.NotAllowed, (await s.UpdateAsync(a.Id, new UpdateAssetRequest { ExpectedVersion = a.Version, Notes = "x" }, "c", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.NotAllowed, (await s.LinkTerminalAsync(a.Id, "T-9", null, a.Version, "c", FleetScope.All, Ct)).Error);
    }

    [Fact]
    public async Task Listing_is_keyset_paged_and_stable()
    {
        var (s, _, _) = Make.Service(tweak: o => o.Assets.MaxPageSize = 2);
        for (var i = 1; i <= 5; i++)
        {
            await Make.Registered(s, $"ATM-{i:0000}", $"SN{i}");
        }

        var seen = new List<string>();
        long after = 0;
        for (var guard = 0; guard < 10; guard++)
        {
            var page = (await s.ListAsync(new AssetQuery { AfterSeq = after, PageSize = 100 }, FleetScope.All, Ct)).Value!;
            Assert.True(page.Items.Count <= 2);
            seen.AddRange(page.Items.Select(a => a.AssetTag));
            if (page.NextAfterSeq is not { } n)
            {
                break;
            }

            after = n;
        }

        Assert.Equal(new[] { "ATM-0001", "ATM-0002", "ATM-0003", "ATM-0004", "ATM-0005" }, seen);
    }

    [Fact]
    public async Task Filters_apply()
    {
        var (s, _, _) = Make.Service();
        await Make.Registered(s, "ATM-0001", "SN1", FleetVendor.Ncr, region: "North");
        await Make.Registered(s, "ATM-0002", "SN2", FleetVendor.Oki, region: "South");
        var r = (await s.ListAsync(new AssetQuery { Vendor = FleetVendor.Oki }, FleetScope.All, Ct)).Value!;
        Assert.Equal("ATM-0002", Assert.Single(r.Items).AssetTag);
        var t = (await s.ListAsync(new AssetQuery { RegionCode = "north" }, FleetScope.All, Ct)).Value!;
        Assert.Equal("ATM-0001", Assert.Single(t.Items).AssetTag);
    }

    [Fact]
    public void Options_validate_and_keep_the_retirement_approvals()
    {
        Assert.Empty(new AssetOptions().Validate());
        var weak = new AssetOptions { RequireDualApprovalFor = [AssetState.Decommissioning] };
        Assert.Equal(3, weak.Validate().Count());
        Assert.NotEmpty(new AssetOptions { AssetTagPattern = "(" }.Validate());
        Assert.NotEmpty(new AssetOptions { MaxPageSize = 0 }.Validate());
    }
}
