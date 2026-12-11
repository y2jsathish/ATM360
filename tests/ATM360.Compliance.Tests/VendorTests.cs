using Atm360.AssetManagement;

namespace Atm360.Compliance.Tests;

public class VendorTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static (VendorService Svc, InMemoryVendorStore Store) Setup(bool enabled = true)
    {
        var store = new InMemoryVendorStore();
        return (new VendorService(store, new ComplianceOptions { Enabled = enabled }, new FixedClock(T0)), store);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static Asset A(string model, FleetVendor v = FleetVendor.Ncr, string bank = "BANKA", AssetState state = AssetState.Active) => new()
    {
        Id = Guid.NewGuid(), BankCode = bank, RegionCode = "North", AssetTag = "T" + Guid.NewGuid().ToString("N")[..6], Vendor = v, Model = model, SerialNumber = "S" + Guid.NewGuid().ToString("N")[..6], State = state, CreatedUtc = T0, CreatedBy = "t", ModifiedUtc = T0,
    };

    [Theory]
    [InlineData("SelfServ*", "SelfServ 84", true)]
    [InlineData("selfserv*", "SelfServ 84", true)]
    [InlineData("*84", "SelfServ 84", true)]
    [InlineData("Self*84", "SelfServ 84", true)]
    [InlineData("SelfServ 84", "SelfServ 84", true)]
    [InlineData("SelfServ 8", "SelfServ 84", false)]
    [InlineData("Serv*", "SelfServ 84", false)]
    [InlineData("*", "anything", true)]
    [InlineData("A*B*C", "AxxBxxC", true)]
    [InlineData("A*B*C", "AxxCxxB", false)]
    public void Wildcard_matching(string pattern, string model, bool expected) => Assert.Equal(expected, VendorService.Matches(pattern, model));

    [Fact]
    public async Task Every_vendor_has_a_profile_even_before_anything_is_saved()
    {
        var (svc, _) = Setup();
        var list = await svc.ProfilesAsync(Ct);
        Assert.Equal(6, list.Count);
        Assert.Contains(list, p => p.Vendor == FleetVendor.DieboldNixdorf && p.DisplayName == "Diebold Nixdorf" && p.Revision == 0);
        Assert.DoesNotContain(list, p => p.Vendor == FleetVendor.Unknown);
    }

    [Fact]
    public async Task Profiles_are_shared_reference_data_with_revisions_and_an_https_link()
    {
        var (svc, _) = Setup();
        var bankOnly = new FleetScope(Banks: new HashSet<string> { "BANKA" });
        Assert.Equal(FleetError.NotAllowed, (await svc.SaveProfileAsync(FleetVendor.Ncr, "NCR", null, null, null, null, 0, "alice", bankOnly, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await svc.SaveProfileAsync(FleetVendor.Ncr, "NCR", null, null, "http://x.example", null, 0, "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await svc.SaveProfileAsync(FleetVendor.Unknown, "x", null, null, null, null, 0, "alice", FleetScope.All, Ct)).Error);
        var p = (await svc.SaveProfileAsync(FleetVendor.Ncr, "NCR Voyix", "Service desk", "+1 555 0100", "https://support.example", "Call the duty manager", 0, "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(1, p.Revision);
        Assert.Equal(FleetError.Conflict, (await svc.SaveProfileAsync(FleetVendor.Ncr, "NCR", null, null, null, null, 0, "alice", FleetScope.All, Ct)).Error);   // exists: send its revision
        Assert.Equal(FleetError.Conflict, (await svc.SaveProfileAsync(FleetVendor.Ncr, "NCR", null, null, null, null, 7, "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(2, (await svc.SaveProfileAsync(FleetVendor.Ncr, "NCR Voyix", "Service desk 2", null, null, null, 1, "alice", FleetScope.All, Ct)).Value!.Revision);
        Assert.Equal("NCR Voyix", (await svc.ProfilesAsync(Ct)).Single(x => x.Vendor == FleetVendor.Ncr).DisplayName);
    }

    [Fact]
    public async Task Model_dates_are_validated_unique_and_the_most_specific_entry_decides()
    {
        var (svc, store) = Setup();
        Assert.Equal(FleetError.Invalid, (await svc.SaveModelAsync(null, FleetVendor.Ncr, "SelfServ*", null, null, null, 0, "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await svc.SaveModelAsync(null, FleetVendor.Ncr, "SelfServ*", T0, T0.AddDays(-1), null, 0, "alice", FleetScope.All, Ct)).Error);
        var broad = (await svc.SaveModelAsync(null, FleetVendor.Ncr, "SelfServ*", T0.AddDays(-400), T0.AddDays(-10), "family", 0, "alice", FleetScope.All, Ct)).Value!;
        Assert.Equal(FleetError.Duplicate, (await svc.SaveModelAsync(null, FleetVendor.Ncr, "selfserv*", T0, null, null, 0, "alice", FleetScope.All, Ct)).Error);
        await svc.SaveModelAsync(null, FleetVendor.Ncr, "SelfServ 84", null, T0.AddDays(500), "extended support", 0, "alice", FleetScope.All, Ct);
        await svc.SaveModelAsync(null, FleetVendor.Oki, "*", T0.AddDays(10), null, null, 0, "alice", FleetScope.All, Ct);
        var models = await store.ModelsAsync(null, Ct);
        Assert.Equal(ModelSupport.Supported, VendorService.SupportFor(A("SelfServ 84"), models, T0));   // the exact entry beats the family
        Assert.Equal(ModelSupport.EndOfSupport, VendorService.SupportFor(A("SelfServ 22"), models, T0));
        Assert.Equal(ModelSupport.Unknown, VendorService.SupportFor(A("Other"), models, T0));
        Assert.Equal(ModelSupport.Supported, VendorService.SupportFor(A("X", FleetVendor.Oki), models, T0));
        Assert.Equal(ModelSupport.EndOfSale, VendorService.SupportFor(A("X", FleetVendor.Oki), models, T0.AddDays(11)));
        Assert.Equal(FleetError.Conflict, (await svc.SaveModelAsync(broad.Id, FleetVendor.Ncr, "SelfServ*", null, T0, null, 5, "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(2, (await svc.SaveModelAsync(broad.Id, FleetVendor.Ncr, "SelfServ*", null, T0.AddDays(100), null, 1, "alice", FleetScope.All, Ct)).Value!.Revision);
        Assert.Equal(FleetError.NotAllowed, (await svc.SaveModelAsync(null, FleetVendor.Ncr, "X", T0, null, null, 0, "bob", new FleetScope(Banks: new HashSet<string> { "BANKA" }), Ct)).Error);
    }

    [Fact]
    public async Task Contracts_follow_the_bank_scope_and_can_be_cancelled()
    {
        var (svc, _) = Setup();
        var bankA = new FleetScope(Banks: new HashSet<string> { "BANKA" });
        Assert.Equal(FleetError.Invalid, (await svc.AddContractAsync(FleetVendor.Ncr, "BANKA", "C-1", null, T0, T0, "alice", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.NotAllowed, (await svc.AddContractAsync(FleetVendor.Ncr, "BANKB", "C-1", null, T0, T0.AddDays(10), "alice", bankA, Ct)).Error);
        var c = (await svc.AddContractAsync(FleetVendor.Ncr, "banka", "C-1", "Gold support", T0.AddDays(-5), T0.AddDays(40), "alice", bankA, Ct)).Value!;
        Assert.Equal("BANKA", c.BankCode);
        Assert.Equal(FleetError.Duplicate, (await svc.AddContractAsync(FleetVendor.Ncr, "BANKA", "c-1", null, T0, T0.AddDays(10), "alice", bankA, Ct)).Error);
        await svc.AddContractAsync(FleetVendor.Ncr, "BANKB", "C-2", null, T0, T0.AddDays(10), "alice", FleetScope.All, Ct);
        Assert.Single(await svc.ContractsAsync(null, null, bankA, Ct));
        Assert.Equal(2, (await svc.ContractsAsync(FleetVendor.Ncr, null, FleetScope.All, Ct)).Count);
        Assert.Equal(FleetError.NotFound, (await svc.CancelContractAsync(c.Id, c.Revision, "bob", new FleetScope(Banks: new HashSet<string> { "BANKB" }), Ct)).Error);
        Assert.Equal(FleetError.Conflict, (await svc.CancelContractAsync(c.Id, 9, "bob", bankA, Ct)).Error);
        Assert.NotNull((await svc.CancelContractAsync(c.Id, c.Revision, "bob", bankA, Ct)).Value!.CancelledBy);
    }

    [Fact]
    public async Task The_summary_counts_support_status_and_contracts_per_vendor()
    {
        var (svc, _) = Setup();
        await svc.SaveModelAsync(null, FleetVendor.Ncr, "Old*", null, T0.AddDays(-1), null, 0, "alice", FleetScope.All, Ct);
        await svc.SaveModelAsync(null, FleetVendor.Ncr, "New*", null, T0.AddDays(900), null, 0, "alice", FleetScope.All, Ct);
        await svc.AddContractAsync(FleetVendor.Ncr, "BANKA", "C-1", null, T0.AddDays(-5), T0.AddDays(40), "alice", FleetScope.All, Ct);
        await svc.AddContractAsync(FleetVendor.Ncr, "BANKA", "C-2", null, T0.AddDays(-5), T0.AddDays(400), "alice", FleetScope.All, Ct);
        var assets = new[] { A("Old 1"), A("Old 2"), A("New 1"), A("Mystery"), A("Old 3", state: AssetState.Disposed), A("Z", FleetVendor.Hyosung) };
        var sum = await svc.SummaryAsync(assets, FleetScope.All, Ct);
        Assert.Equal(6, sum.Count);
        var ncr = sum.Single(s => s.Vendor == FleetVendor.Ncr);
        Assert.Equal((4, 1, 2, 1), (ncr.Assets, ncr.Supported, ncr.EndOfSupport, ncr.Unknown));
        Assert.Equal((2, 1), (ncr.ActiveContracts, ncr.ContractsExpiringSoon));
        Assert.Equal(1, sum.Single(s => s.Vendor == FleetVendor.Hyosung).Assets);
        Assert.Equal(0, sum.Single(s => s.Vendor == FleetVendor.Oki).Assets);
    }
}
