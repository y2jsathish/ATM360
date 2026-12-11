using Atm360.AssetManagement;
using Atm360.Inventory;

namespace Atm360.FirmwareManagement.Tests;

public class FirmwareTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly string Hash = new('a', 64);

    private static FirmwareCatalogue Catalogue() => new(new InMemoryFirmwareStore(), TimeProvider.System);

    private static RegisterFirmwareRequest Req(string version = "2.0", string model = "SelfServ*", string? min = null, FleetVendor vendor = FleetVendor.Ncr) => new()
    {
        Vendor = vendor, Class = ComponentClass.ReceiptPrinter, Manufacturer = "Maker", ModelPattern = model, FirmwareVersion = version, Sha256 = Hash, SizeBytes = 1024, StorageRef = "vault://fw/printer/" + version, MinCurrentVersion = min,
    };

    private static async Task<FirmwareImage> Approved(FirmwareCatalogue c, string version = "2.0", string? min = null)
    {
        var r = (await c.RegisterAsync(Req(version, min: min), "alice", Ct)).Value!;
        return (await c.ApproveAsync(r.Id, r.Revision, "bob", Ct)).Value!;
    }

    private static Asset A(FleetVendor v = FleetVendor.Ncr, string model = "SelfServ 84") => new()
    {
        Id = Guid.NewGuid(), BankCode = "B", RegionCode = "R", AssetTag = "T" + Guid.NewGuid().ToString("N")[..6], Vendor = v, Model = model, SerialNumber = Guid.NewGuid().ToString("N")[..8],
        CreatedUtc = T0, CreatedBy = "t", ModifiedUtc = T0, State = AssetState.Active,
    };

    private static HardwareComponentRecord H(Asset a, string? fw, string? model = "SelfServ Printer", string name = "PTR1") =>
        new(a.Id, ComponentClass.ReceiptPrinter, name, "Maker", model, "S1", fw, T0, T0, null);

    [Fact]
    public async Task Register_validates_hash_size_pattern_and_version()
    {
        var c = Catalogue();
        Assert.Equal(FleetError.Invalid, (await c.RegisterAsync(Req() with { Sha256 = "xyz" }, "a", Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await c.RegisterAsync(Req() with { SizeBytes = 0 }, "a", Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await c.RegisterAsync(Req(model: "bad;pattern"), "a", Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await c.RegisterAsync(Req(version: "abc"), "a", Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await c.RegisterAsync(Req(vendor: FleetVendor.Unknown), "a", Ct)).Error);
        var ok = await c.RegisterAsync(Req() with { Sha256 = new string('A', 64) }, "a", Ct);
        Assert.True(ok.Ok, ok.Message);
        Assert.Equal(new string('a', 64), ok.Value!.Sha256);
        Assert.Equal(ReleaseStatus.Draft, ok.Value.Status);
    }

    [Fact]
    public async Task Same_release_twice_is_a_duplicate()
    {
        var c = Catalogue();
        await c.RegisterAsync(Req(), "a", Ct);
        Assert.Equal(FleetError.Duplicate, (await c.RegisterAsync(Req(), "a", Ct)).Error);
    }

    [Fact]
    public async Task Approval_needs_a_different_person_and_a_draft()
    {
        var c = Catalogue();
        var r = (await c.RegisterAsync(Req(), "alice", Ct)).Value!;
        Assert.Equal(FleetError.NeedsApproval, (await c.ApproveAsync(r.Id, r.Revision, "ALICE", Ct)).Error);
        var ok = await c.ApproveAsync(r.Id, r.Revision, "bob", Ct);
        Assert.True(ok.Ok);
        Assert.Equal("bob", ok.Value!.ApprovedBy);
        Assert.Equal(FleetError.NotAllowed, (await c.ApproveAsync(r.Id, ok.Value.Revision, "carol", Ct)).Error);
    }

    [Fact]
    public async Task Approval_with_a_stale_revision_is_a_conflict()
    {
        var c = Catalogue();
        var r = (await c.RegisterAsync(Req(), "alice", Ct)).Value!;
        Assert.Equal(FleetError.Conflict, (await c.ApproveAsync(r.Id, r.Revision + 5, "bob", Ct)).Error);
    }

    [Fact]
    public async Task Retiring_follows_the_allowed_moves_and_needs_a_reason()
    {
        var c = Catalogue();
        var a = await Approved(c);
        Assert.Equal(FleetError.Invalid, (await c.RetireAsync(a.Id, a.Revision, ReleaseStatus.Revoked, " ", "x", Ct)).Error);
        var dep = (await c.RetireAsync(a.Id, a.Revision, ReleaseStatus.Deprecated, "superseded", "carol", Ct)).Value!;
        Assert.Equal(ReleaseStatus.Deprecated, dep.Status);
        Assert.Equal(FleetError.NotAllowed, (await c.RetireAsync(a.Id, dep.Revision, ReleaseStatus.Approved, "undo", "carol", Ct)).Error);
        var rev = await c.RetireAsync(a.Id, dep.Revision, ReleaseStatus.Revoked, "vendor recall", "carol", Ct);
        Assert.Equal(ReleaseStatus.Revoked, rev.Value!.Status);
        Assert.Contains("vendor recall", rev.Value.StatusReason);
    }

    [Theory]
    [InlineData("SelfServ*", "SelfServ Printer", true)]
    [InlineData("selfserv*", "SelfServ Printer", true)]
    [InlineData("*", null, true)]
    [InlineData("SelfServ*", null, false)]
    [InlineData("Other*", "SelfServ Printer", false)]
    [InlineData("SelfServ Printer", "SelfServ Printer", true)]
    public void Model_patterns_use_star_only(string pattern, string? model, bool expected)
    {
        Assert.Equal(expected, Patterns.IsMatch(pattern, model));
    }

    [Fact]
    public async Task Advisor_recommends_the_newest_approved_release_for_older_parts()
    {
        var c = Catalogue();
        await Approved(c, "2.0");
        var latest = await Approved(c, "2.10");
        var a = A();
        var f = Assert.Single(FirmwareAdvisor.Evaluate([a], [H(a, "1.5")], await c.ListAsync(null, null, null, Ct)));
        Assert.Equal(FirmwareFindingKind.Outdated, f.Kind);
        Assert.Equal("2.10", f.TargetVersion);
        Assert.Equal(latest.Id, f.TargetImageId);
    }

    [Fact]
    public async Task Advisor_is_quiet_when_current_or_ahead_or_nothing_matches()
    {
        var c = Catalogue();
        await Approved(c, "2.0");
        var list = await c.ListAsync(null, null, null, Ct);
        var a = A();
        Assert.Empty(FirmwareAdvisor.Evaluate([a], [H(a, "2.0")], list));
        Assert.Empty(FirmwareAdvisor.Evaluate([a], [H(a, "3.0")], list));
        var other = A(FleetVendor.Oki);
        Assert.Empty(FirmwareAdvisor.Evaluate([other], [H(other, "1.0")], list));
    }

    [Fact]
    public async Task Draft_and_deprecated_releases_are_never_recommended()
    {
        var c = Catalogue();
        await c.RegisterAsync(Req("9.0"), "alice", Ct);
        var dep = await Approved(c, "8.0");
        await c.RetireAsync(dep.Id, dep.Revision, ReleaseStatus.Deprecated, "old", "x", Ct);
        var a = A();
        Assert.Empty(FirmwareAdvisor.Evaluate([a], [H(a, "1.0")], await c.ListAsync(null, null, null, Ct)));
    }

    [Fact]
    public async Task Part_running_a_revoked_release_is_flagged()
    {
        var c = Catalogue();
        var bad = await Approved(c, "1.5");
        await c.RetireAsync(bad.Id, bad.Revision, ReleaseStatus.Revoked, "recall", "x", Ct);
        var a = A();
        var f = Assert.Single(FirmwareAdvisor.Evaluate([a], [H(a, "1.5")], await c.ListAsync(null, null, null, Ct)));
        Assert.Equal(FirmwareFindingKind.RunningRevoked, f.Kind);
    }

    [Fact]
    public async Task Minimum_start_version_asks_for_an_intermediate_release()
    {
        var c = Catalogue();
        await Approved(c, "3.0", min: "2.0");
        var a = A();
        Assert.Equal(FirmwareFindingKind.NeedsIntermediate, Assert.Single(FirmwareAdvisor.Evaluate([a], [H(a, "1.0")], await c.ListAsync(null, null, null, Ct))).Kind);
        Assert.Equal(FirmwareFindingKind.Outdated, Assert.Single(FirmwareAdvisor.Evaluate([a], [H(a, "2.5")], await c.ListAsync(null, null, null, Ct))).Kind);
    }

    [Fact]
    public async Task Unreported_version_is_called_out_and_removed_parts_and_ended_assets_are_ignored()
    {
        var c = Catalogue();
        await Approved(c, "2.0");
        var list = await c.ListAsync(null, null, null, Ct);
        var a = A();
        Assert.Equal(FirmwareFindingKind.UnknownVersion, Assert.Single(FirmwareAdvisor.Evaluate([a], [H(a, null)], list)).Kind);
        Assert.Empty(FirmwareAdvisor.Evaluate([a], [H(a, "1.0") with { RemovedUtc = T0 }], list));
        Assert.Empty(FirmwareAdvisor.Evaluate([a with { State = AssetState.Disposed }], [H(a, "1.0")], list));
    }
}
