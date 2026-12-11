using Atm360.AssetManagement;

namespace Atm360.CertificateManagement.Tests;

public class CertificateTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan t) => _now += t;
    }

    private sealed record Env(CertificateService Svc, Clock Clock, Asset Asset, CertificateOptions Options);

    private static async Task<Env> Setup(bool enabled = true, string terminal = "ATM001")
    {
        var assets = new InMemoryAssetStore();
        var clock = new Clock(T0);
        var a = new Asset { Id = Guid.NewGuid(), BankCode = "BANKA", RegionCode = "North", AssetTag = "ATM-0001", Vendor = FleetVendor.Ncr, Model = "M", SerialNumber = "SN1", TerminalId = terminal, CreatedUtc = T0, CreatedBy = "t", ModifiedUtc = T0, State = AssetState.Active };
        Assert.Equal(StoreOutcome.Ok, await assets.AddAsync(a, new AssetStateChange(a.Id, null, AssetState.Active, T0, "t", null, null, null), Ct));
        var o = new CertificateOptions { Enabled = enabled };
        return new Env(new CertificateService(new InMemoryCertificateStore(), assets, o, clock), clock, a, o);
    }

    private static CertificateObservation Obs(string thumb = "AA", string terminal = "ATM001", int validDays = 365, DateTimeOffset? from = null, string alg = "RSA", int bits = 2048, string? subject = null, CertificatePurpose purpose = CertificatePurpose.AgentClientAuth) => new()
    {
        Purpose = purpose, TerminalId = purpose == CertificatePurpose.AgentClientAuth ? terminal : null, BankCode = purpose == CertificatePurpose.AgentClientAuth ? null : "BANKA", RegionCode = purpose == CertificatePurpose.AgentClientAuth ? null : "North",
        Thumbprint = new string(thumb[0], 40), Subject = subject ?? $"CN={terminal}, O=Bank", Issuer = "CN=Bank CA", SerialNumber = "0A1B", NotBeforeUtc = from ?? T0.AddDays(-1), NotAfterUtc = (from ?? T0.AddDays(-1)).AddDays(validDays), KeyAlgorithm = alg, KeySizeBits = bits, Source = "CA export",
    };

    [Fact]
    public async Task Off_by_default()
    {
        var e = await Setup(enabled: false);
        Assert.Equal(FleetError.Disabled, (await e.Svc.ObserveAsync(Obs(), "svc", FleetScope.All, Ct)).Error);
        Assert.False(new CertificateOptions().Enabled);
    }

    [Fact]
    public async Task A_terminal_certificate_takes_bank_region_and_vendor_from_the_asset()
    {
        var e = await Setup();
        var r = await e.Svc.ObserveAsync(Obs() with { BankCode = "OTHER", RegionCode = "Elsewhere" }, "svc", FleetScope.All, Ct);
        Assert.True(r.Ok, r.Message);
        Assert.Equal("BANKA", r.Value!.BankCode);
        Assert.Equal("North", r.Value.RegionCode);
        Assert.Equal(FleetVendor.Ncr, r.Value.Vendor);
        Assert.Equal(e.Asset.Id, r.Value.AssetId);
        Assert.Equal(new string('A', 40), r.Value.Thumbprint);
    }

    [Theory]
    [InlineData("zz")]
    [InlineData("")]
    public async Task Bad_thumbprints_are_refused(string thumb)
    {
        var e = await Setup();
        var r = await e.Svc.ObserveAsync(Obs() with { Thumbprint = thumb }, "svc", FleetScope.All, Ct);
        Assert.Equal(FleetError.Invalid, r.Error);
    }

    [Fact]
    public async Task Key_material_and_bad_dates_are_refused()
    {
        var e = await Setup();
        Assert.Equal(FleetError.Invalid, (await e.Svc.ObserveAsync(Obs() with { Subject = "-----BEGIN PRIVATE KEY-----" }, "svc", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await e.Svc.ObserveAsync(Obs() with { NotAfterUtc = T0.AddDays(-10) }, "svc", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await e.Svc.ObserveAsync(Obs() with { KeySizeBits = 1 }, "svc", FleetScope.All, Ct)).Error);
    }

    [Fact]
    public async Task Unknown_terminal_is_not_found_and_server_certificates_need_a_bank_and_region()
    {
        var e = await Setup();
        Assert.Equal(FleetError.NotFound, (await e.Svc.ObserveAsync(Obs(terminal: "NOPE"), "svc", FleetScope.All, Ct)).Error);
        Assert.Equal(FleetError.Invalid, (await e.Svc.ObserveAsync(Obs(purpose: CertificatePurpose.ServerTls) with { BankCode = null }, "svc", FleetScope.All, Ct)).Error);
        Assert.True((await e.Svc.ObserveAsync(Obs(purpose: CertificatePurpose.ServerTls, subject: "CN=api.bank"), "svc", FleetScope.All, Ct)).Ok);
    }

    [Fact]
    public async Task Same_thumbprint_again_only_refreshes_last_seen()
    {
        var e = await Setup();
        var first = (await e.Svc.ObserveAsync(Obs(), "svc", FleetScope.All, Ct)).Value!;
        e.Clock.Advance(TimeSpan.FromDays(1));
        var again = (await e.Svc.ObserveAsync(Obs(), "svc", FleetScope.All, Ct)).Value!;
        Assert.Equal(first.Id, again.Id);
        Assert.Equal(first.FirstSeenUtc, again.FirstSeenUtc);
        Assert.True(again.LastSeenUtc > first.LastSeenUtc);
        Assert.Single((await e.Svc.ListAsync(new CertificateQuery(), FleetScope.All, Ct)).Items);
    }

    [Fact]
    public async Task Newer_certificate_supersedes_the_older_one_and_completes_the_renewal()
    {
        var e = await Setup();
        var old = (await e.Svc.ObserveAsync(Obs("A", validDays: 30), "svc", FleetScope.All, Ct)).Value!;
        var renewal = (await e.Svc.OpenRenewalAsync(old.Id, "due", "ops", FleetScope.All, Ct)).Value!;
        var moved = await e.Svc.MoveRenewalAsync(renewal.Id, RenewalState.InProgress, renewal.Revision, FleetScope.All, Ct);
        Assert.Equal(RenewalState.InProgress, moved.Value!.State);

        var fresh = (await e.Svc.ObserveAsync(Obs("B", validDays: 365), "svc", FleetScope.All, Ct)).Value!;
        Assert.Equal(CertificateState.Superseded, (await e.Svc.GetAsync(old.Id, FleetScope.All, Ct)).Value!.State);
        Assert.Equal(CertificateState.Active, fresh.State);
        var done = Assert.Single(await e.Svc.RenewalsAsync(RenewalState.Completed, Ct));
        Assert.Equal(fresh.Thumbprint, done.ReplacementThumbprint);
    }

    [Fact]
    public async Task An_older_certificate_does_not_supersede_a_newer_one()
    {
        var e = await Setup();
        var newer = (await e.Svc.ObserveAsync(Obs("B", validDays: 700), "svc", FleetScope.All, Ct)).Value!;
        await e.Svc.ObserveAsync(Obs("A", validDays: 30), "svc", FleetScope.All, Ct);
        Assert.Equal(CertificateState.Active, (await e.Svc.GetAsync(newer.Id, FleetScope.All, Ct)).Value!.State);
    }

    [Fact]
    public async Task Server_certificates_with_the_same_subject_supersede_each_other()
    {
        var e = await Setup();
        var a = (await e.Svc.ObserveAsync(Obs("A", validDays: 30, purpose: CertificatePurpose.ServerTls, subject: "CN=api.bank"), "svc", FleetScope.All, Ct)).Value!;
        await e.Svc.ObserveAsync(Obs("B", validDays: 400, purpose: CertificatePurpose.ServerTls, subject: "CN=api.bank"), "svc", FleetScope.All, Ct);
        await e.Svc.ObserveAsync(Obs("C", validDays: 400, purpose: CertificatePurpose.ServerTls, subject: "CN=other.bank"), "svc", FleetScope.All, Ct);
        Assert.Equal(CertificateState.Superseded, (await e.Svc.GetAsync(a.Id, FleetScope.All, Ct)).Value!.State);
        Assert.Equal(2, (await e.Svc.ListAsync(new CertificateQuery { State = CertificateState.Active }, FleetScope.All, Ct)).Items.Count);
    }

    [Fact]
    public async Task Scope_limits_who_can_see_and_record_certificates()
    {
        var e = await Setup();
        var c = (await e.Svc.ObserveAsync(Obs(), "svc", FleetScope.All, Ct)).Value!;
        var other = new FleetScope(Banks: new HashSet<string> { "BANKB" });
        Assert.Equal(FleetError.NotFound, (await e.Svc.GetAsync(c.Id, other, Ct)).Error);
        Assert.Empty((await e.Svc.ListAsync(new CertificateQuery(), other, Ct)).Items);
        Assert.Equal(FleetError.NotFound, (await e.Svc.ObserveAsync(Obs("BB"), "svc", other, Ct)).Error);
        Assert.Equal(FleetError.NotFound, (await e.Svc.RevokeAsync(c.Id, c.Revision, "x", "ops", other, Ct)).Error);
        var vendorOnly = new FleetScope(Vendors: new HashSet<FleetVendor> { FleetVendor.Oki });
        Assert.Empty((await e.Svc.ListAsync(new CertificateQuery(), vendorOnly, Ct)).Items);
    }

    [Fact]
    public async Task Revoking_needs_a_reason_and_shows_in_the_advisory_list()
    {
        var e = await Setup();
        var c = (await e.Svc.ObserveAsync(Obs(), "svc", FleetScope.All, Ct)).Value!;
        Assert.Equal(FleetError.Invalid, (await e.Svc.RevokeAsync(c.Id, c.Revision, " ", "ops", FleetScope.All, Ct)).Error);
        var r = await e.Svc.RevokeAsync(c.Id, c.Revision, "key exposed", "ops", FleetScope.All, Ct);
        Assert.Equal(CertificateState.Revoked, r.Value!.State);
        Assert.Equal(CertificateHealth.Revoked, e.Svc.Assess(r.Value).Health);
        Assert.Equal(new[] { c.Thumbprint }, (await e.Svc.RevokedThumbprintsAsync(FleetScope.All, Ct)).ToArray());
        Assert.Equal(FleetError.NotAllowed, (await e.Svc.RevokeAsync(c.Id, r.Value.Revision, "again", "ops", FleetScope.All, Ct)).Error);
    }

    [Fact]
    public async Task Revoke_with_a_stale_revision_is_a_conflict()
    {
        var e = await Setup();
        var c = (await e.Svc.ObserveAsync(Obs(), "svc", FleetScope.All, Ct)).Value!;
        Assert.Equal(FleetError.Conflict, (await e.Svc.RevokeAsync(c.Id, c.Revision + 3, "x", "ops", FleetScope.All, Ct)).Error);
    }

    [Fact]
    public async Task Assessment_covers_expiry_weak_keys_and_wrong_subjects()
    {
        var e = await Setup();
        CertificateRecord Rec(CertificateObservation o) => e.Svc.ObserveAsync(o, "svc", FleetScope.All, Ct).GetAwaiter().GetResult().Value!;
        Assert.Equal(CertificateHealth.Good, e.Svc.Assess(Rec(Obs("1", validDays: 400))).Health);
        var soon = e.Svc.Assess(Rec(Obs("2", terminal: "ATM001", validDays: 30, from: T0.AddDays(-1), subject: "CN=ATM001")));
        Assert.Equal(CertificateHealth.RenewSoon, soon.Health);
        Assert.InRange(soon.DaysToExpiry!.Value, 27, 29);
        Assert.Equal(CertificateHealth.WeakKey, e.Svc.Assess(Rec(Obs("3", bits: 1024, validDays: 900))).Health);
        Assert.Equal(CertificateHealth.WeakKey, e.Svc.Assess(Rec(Obs("4", alg: "DSA", validDays: 901))).Health);
        Assert.Equal(CertificateHealth.WrongSubject, e.Svc.Assess(Rec(Obs("5", subject: "CN=ATM999", validDays: 902))).Health);
        e.Clock.Advance(TimeSpan.FromDays(1000));
        Assert.Equal(CertificateHealth.Expired, e.Svc.Assess(Rec(Obs("6", validDays: 10, from: T0.AddDays(-400)))).Health);
    }

    [Fact]
    public void Options_validate()
    {
        Assert.Empty(new CertificateOptions().Validate());
        Assert.NotEmpty(new CertificateOptions { MinRsaBits = 1024 }.Validate());
        Assert.NotEmpty(new CertificateOptions { RenewalWarningDays = 0 }.Validate());
        Assert.NotEmpty(new CertificateOptions { AgentSubjectPattern = "(" }.Validate());
    }

    [Fact]
    public async Task Expiry_report_buckets_active_certificates_and_lists_the_soonest()
    {
        var e = await Setup();
        await e.Svc.ObserveAsync(Obs("1", validDays: 20, from: T0), "svc", FleetScope.All, Ct);
        await e.Svc.ObserveAsync(Obs("3", validDays: 200, from: T0, purpose: CertificatePurpose.ServerTls, subject: "CN=s"), "svc", FleetScope.All, Ct);
        await e.Svc.ObserveAsync(Obs("4", validDays: 40, from: T0, purpose: CertificatePurpose.ServerTls, subject: "CN=t"), "svc", FleetScope.All, Ct);
        var rep = await e.Svc.ReportAsync(new CertificateQuery(), FleetScope.All, Ct);
        Assert.Equal(3, rep.Total);
        Assert.Equal(1, rep.Buckets.Single(b => b.Label == "7-30 days").Count);
        Assert.Equal(1, rep.Buckets.Single(b => b.Label == "30-60 days").Count);
        Assert.Equal(1, rep.Buckets.Single(b => b.Label == "90+ days").Count);
        Assert.Equal(new[] { 20, 40, 200 }, rep.Soonest.Select(c => (int)(c.NotAfterUtc - T0).TotalDays).ToArray());
    }

    [Fact]
    public async Task Renewals_due_lists_only_certificates_in_the_window_without_an_open_renewal()
    {
        var e = await Setup();
        var soon = (await e.Svc.ObserveAsync(Obs("1", validDays: 30, from: T0), "svc", FleetScope.All, Ct)).Value!;
        await e.Svc.ObserveAsync(Obs("2", validDays: 500, from: T0, purpose: CertificatePurpose.ServerTls, subject: "CN=s"), "svc", FleetScope.All, Ct);
        Assert.Equal(soon.Id, Assert.Single(await e.Svc.RenewalsDueAsync(FleetScope.All, Ct)).Id);
        await e.Svc.OpenRenewalAsync(soon.Id, null, "ops", FleetScope.All, Ct);
        Assert.Empty(await e.Svc.RenewalsDueAsync(FleetScope.All, Ct));
        Assert.Equal(FleetError.Duplicate, (await e.Svc.OpenRenewalAsync(soon.Id, null, "ops", FleetScope.All, Ct)).Error);
    }

    [Fact]
    public async Task Renewal_moves_are_limited()
    {
        var e = await Setup();
        var c = (await e.Svc.ObserveAsync(Obs(), "svc", FleetScope.All, Ct)).Value!;
        var r = (await e.Svc.OpenRenewalAsync(c.Id, "n", "ops", FleetScope.All, Ct)).Value!;
        Assert.Equal(FleetError.NotAllowed, (await e.Svc.MoveRenewalAsync(r.Id, RenewalState.Completed, r.Revision, FleetScope.All, Ct)).Error);
        var cancelled = (await e.Svc.MoveRenewalAsync(r.Id, RenewalState.Cancelled, r.Revision, FleetScope.All, Ct)).Value!;
        Assert.Equal(FleetError.NotAllowed, (await e.Svc.MoveRenewalAsync(r.Id, RenewalState.InProgress, cancelled.Revision, FleetScope.All, Ct)).Error);
        Assert.True((await e.Svc.OpenRenewalAsync(c.Id, null, "ops", FleetScope.All, Ct)).Ok);
    }
}
