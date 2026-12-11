using Atm360.AssetManagement;
using Atm360.CertificateManagement;
using Atm360.FirmwareManagement;
using Atm360.Inventory;

namespace Atm360.Compliance.Tests;

public class EngineTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly ComplianceOptions O = new() { Enabled = true };
    private static readonly IReadOnlySet<string> All = ComplianceEngine.Controls.Select(c => c.Id).ToHashSet();

    private static Asset A(AssetState state = AssetState.Active, string? terminal = "ATM001", string bank = "BANKA", DateTimeOffset? warranty = null, OwnershipType own = OwnershipType.Owned, DateTimeOffset? lease = null) => new()
    {
        Id = Guid.NewGuid(), BankCode = bank, RegionCode = "North", AssetTag = "TAG" + Guid.NewGuid().ToString("N")[..6], Vendor = FleetVendor.Ncr, Model = "SelfServ 84", SerialNumber = "S" + Guid.NewGuid().ToString("N")[..6],
        TerminalId = terminal, State = state, WarrantyEndUtc = warranty, Ownership = own, LeaseEndUtc = lease, CreatedUtc = Now, CreatedBy = "t", ModifiedUtc = Now,
    };

    private static ComplianceInput In(Asset a, IReadOnlyList<HardwareComponentRecord>? hw = null, IReadOnlyList<SoftwareRecord>? sw = null, IReadOnlyList<DriftResult>? drift = null, IReadOnlyList<FirmwareFinding>? fw = null,
        IReadOnlyList<(CertificateRecord Cert, CertificateAssessment Assessment)>? certs = null, ModelSupport support = ModelSupport.Supported, bool fresh = true) =>
        new(a, hw ?? [], sw ?? (fresh ? [new SoftwareRecord(a.Id, SoftwareKind.Bios, "BIOS", "1", Now.AddDays(-30), Now.AddDays(-1), null)] : []), drift ?? [], fw ?? [], certs ?? [], support);

    private static IReadOnlyList<Finding> Check(ComplianceInput i, IReadOnlySet<string>? assessable = null) => ComplianceEngine.Check(i, Now, O, assessable ?? All);

    [Fact]
    public void A_clean_active_asset_has_no_findings()
    {
        Assert.Empty(Check(In(A())));
    }

    [Fact]
    public void Only_operational_assets_are_judged_and_ended_ones_not_at_all()
    {
        Assert.Empty(Check(In(A(AssetState.Ordered, terminal: null, warranty: Now.AddDays(-5)), fresh: false)));
        Assert.Empty(Check(In(A(AssetState.Decommissioned, terminal: null, warranty: Now.AddDays(-5)), fresh: false)));
        Assert.Empty(Check(In(A(AssetState.Disposed, terminal: null), fresh: false)));
        Assert.Single(Check(In(A(AssetState.Active, terminal: null))), f => f.ControlId == ComplianceEngine.Linked);
        Assert.DoesNotContain(Check(In(A(AssetState.Maintenance, terminal: null))), f => f.ControlId == ComplianceEngine.Linked);   // only Active needs a terminal
    }

    [Fact]
    public void Warranty_and_lease_windows()
    {
        Assert.Contains(Check(In(A(warranty: Now.AddDays(-1)))), f => f.ControlId == ComplianceEngine.Warranty && f.Detail.Contains("ended"));
        Assert.Contains(Check(In(A(warranty: Now.AddDays(30)))), f => f.ControlId == ComplianceEngine.Warranty && f.Detail.Contains("ends"));
        Assert.Empty(Check(In(A(warranty: Now.AddDays(200)))));
        Assert.Contains(Check(In(A(own: OwnershipType.Leased, lease: Now.AddDays(30)))), f => f.ControlId == ComplianceEngine.Lease);
        Assert.Empty(Check(In(A(own: OwnershipType.Owned, lease: Now.AddDays(30)))));   // a lease date means nothing for an owned asset
    }

    [Fact]
    public void Inventory_must_be_recent()
    {
        Assert.Contains(Check(In(A(), fresh: false)), f => f.ControlId == ComplianceEngine.InventoryFresh && f.Detail.Contains("No inventory"));
        var stale = A();
        Assert.Contains(Check(In(stale, sw: [new SoftwareRecord(stale.Id, SoftwareKind.Bios, "BIOS", "1", Now.AddDays(-90), Now.AddDays(-20), null)])), f => f.ControlId == ComplianceEngine.InventoryFresh && f.Detail.Contains("Last inventory"));
        var removed = A();
        Assert.Contains(Check(In(removed, sw: [new SoftwareRecord(removed.Id, SoftwareKind.Bios, "BIOS", "1", Now.AddDays(-90), Now.AddDays(-1), Now.AddDays(-1))])), f => f.ControlId == ComplianceEngine.InventoryFresh);   // removed records do not count
    }

    [Fact]
    public void Firmware_findings_map_to_controls()
    {
        var a = A();
        var revoked = new FirmwareFinding(FirmwareFindingKind.RunningRevoked, a.Id, "Printer", ComponentClass.ReceiptPrinter, "P1", "1.0", null, null, "revoked");
        var outdated = new FirmwareFinding(FirmwareFindingKind.Outdated, a.Id, "Printer", ComponentClass.ReceiptPrinter, "P1", "1.0", Guid.NewGuid(), "2.0", "newer");
        var found = Check(In(a, fw: [revoked, outdated]));
        Assert.Equal(FindingSeverity.Critical, found.Single(f => f.ControlId == ComplianceEngine.FirmwareRevoked).Severity);
        Assert.Equal(FindingSeverity.Warning, found.Single(f => f.ControlId == ComplianceEngine.FirmwareCurrent).Severity);
    }

    [Fact]
    public void Drifted_baseline_rules_keep_their_severity_and_compliant_ones_are_ignored()
    {
        var a = A();
        DriftResult D(Severity s, DriftStatus st) => new(a.Id, Guid.NewGuid(), "Standard", new BaselineRule(RuleKind.SoftwareVersion, "Bios|BIOS", RuleOp.AtLeast, "2.0", s), "BIOS", st, "1.0");
        var found = Check(In(a, drift: [D(Severity.Critical, DriftStatus.Drifted), D(Severity.Info, DriftStatus.Drifted), D(Severity.Major, DriftStatus.Compliant), D(Severity.Major, DriftStatus.NotReported)]));
        Assert.Equal(2, found.Count(f => f.ControlId == ComplianceEngine.BaselineDrift));
        Assert.Contains(found, f => f.Severity == FindingSeverity.Critical);
        Assert.Contains(found, f => f.Severity == FindingSeverity.Info);
    }

    [Fact]
    public void Unhealthy_certificates_fail_and_expired_or_revoked_are_critical()
    {
        var a = A();
        CertificateRecord Cert(char t) => new()
        {
            Id = Guid.NewGuid(), BankCode = "BANKA", RegionCode = "North", Purpose = CertificatePurpose.AgentClientAuth, TerminalId = "ATM001", Thumbprint = new string(t, 40), Subject = "CN=ATM001", Issuer = "CN=CA", SerialNumber = "01",
            NotBeforeUtc = Now.AddDays(-100), NotAfterUtc = Now.AddDays(10), KeyAlgorithm = "RSA", KeySizeBits = 2048, FirstSeenUtc = Now, LastSeenUtc = Now, Source = "t",
        };
        var certs = new (CertificateRecord, CertificateAssessment)[]
        {
            (Cert('A'), new CertificateAssessment(CertificateHealth.Good, 300, "ok")),
            (Cert('B'), new CertificateAssessment(CertificateHealth.RenewSoon, 10, "soon")),
            (Cert('C'), new CertificateAssessment(CertificateHealth.Expired, -1, "gone")),
            (Cert('D'), new CertificateAssessment(CertificateHealth.Superseded, null, "old")),
        };
        var found = Check(In(a, certs: certs)).Where(f => f.ControlId == ComplianceEngine.Certificates).ToList();
        Assert.Equal(2, found.Count);
        Assert.Contains(found, f => f.Severity == FindingSeverity.Critical);
        Assert.Contains(found, f => f.Severity == FindingSeverity.Major);
    }

    [Fact]
    public void A_model_past_end_of_support_fails_but_unknown_does_not()
    {
        Assert.Contains(Check(In(A(), support: ModelSupport.EndOfSupport)), f => f.ControlId == ComplianceEngine.VendorSupport);
        Assert.Empty(Check(In(A(), support: ModelSupport.EndOfSale)));
        Assert.Empty(Check(In(A(), support: ModelSupport.Unknown)));
    }

    [Fact]
    public void Controls_without_data_are_not_assessed()
    {
        var a = A(terminal: null, warranty: Now.AddDays(-5));
        Assert.Empty(Check(In(a, fresh: false), new HashSet<string>()));
        var report = ComplianceEngine.Evaluate(new ComplianceBatch([In(a, fresh: false)], false, new HashSet<string> { ComplianceEngine.Linked }), [], Now, O);
        Assert.Single(report.Controls, c => c.Assessed);
        Assert.Equal(0.0, report.Score!.Value);
        Assert.Single(report.Findings);
    }

    [Fact]
    public void Exceptions_waive_a_failure_until_they_expire_and_do_not_waive_other_controls()
    {
        var a = A(terminal: null, warranty: Now.AddDays(-5));
        ComplianceException Ex(string control, ExceptionState st, int days) => new()
        {
            Id = Guid.NewGuid(), ControlId = control, AssetId = a.Id, BankCode = a.BankCode, RegionCode = a.RegionCode, Reason = "r", ExpiresUtc = Now.AddDays(days), State = st, RequestedBy = "alice", CreatedUtc = Now,
        };
        var batch = new ComplianceBatch([In(a)], false, All);
        var plain = ComplianceEngine.Evaluate(batch, [], Now, O);
        Assert.Equal(2, plain.Findings.Count);

        var waived = ComplianceEngine.Evaluate(batch, [Ex(ComplianceEngine.Linked, ExceptionState.Approved, 10)], Now, O);
        Assert.Single(waived.Findings);
        Assert.Equal(1, waived.Controls.Single(c => c.Control.Id == ComplianceEngine.Linked).Waived);
        Assert.Equal(0, waived.Controls.Single(c => c.Control.Id == ComplianceEngine.Linked).Failed);

        Assert.Equal(2, ComplianceEngine.Evaluate(batch, [Ex(ComplianceEngine.Linked, ExceptionState.Approved, -1)], Now, O).Findings.Count);   // expired
        Assert.Equal(2, ComplianceEngine.Evaluate(batch, [Ex(ComplianceEngine.Linked, ExceptionState.Pending, 10)], Now, O).Findings.Count);    // not approved
        Assert.Equal(2, ComplianceEngine.Evaluate(batch, [Ex(ComplianceEngine.Linked, ExceptionState.Revoked, 10)], Now, O).Findings.Count);
    }

    [Fact]
    public void Score_is_passed_over_passed_plus_failed_and_split_by_bank()
    {
        var good = A(bank: "BANKA");
        var bad = A(bank: "BANKB", terminal: null);
        var report = ComplianceEngine.Evaluate(new ComplianceBatch([In(good), In(bad)], false, All), [], Now, O);
        Assert.Equal(2, report.AssetsChecked);
        Assert.Equal(100.0, report.ScoreByBank["BANKA"]!.Value);
        Assert.True(report.ScoreByBank["BANKB"]!.Value < 100);
        Assert.InRange(report.Score!.Value, 50, 99.9);
        Assert.Null(ComplianceEngine.Score(0, 0));
        Assert.Equal(75.0, ComplianceEngine.Score(3, 1)!.Value);
    }

    [Fact]
    public void Findings_are_ordered_worst_first_and_ended_assets_are_not_counted()
    {
        var a = A(terminal: null, warranty: Now.AddDays(-1));
        var report = ComplianceEngine.Evaluate(new ComplianceBatch([In(a), In(A(AssetState.Disposed))], false, All), [], Now, O);
        Assert.Equal(1, report.AssetsChecked);
        Assert.Equal(FindingSeverity.Major, report.Findings[0].Severity);
        Assert.Equal(FindingSeverity.Warning, report.Findings[^1].Severity);
    }

    [Fact]
    public void Control_ids_are_unique_and_known()
    {
        Assert.Equal(ComplianceEngine.Controls.Count, ComplianceEngine.Controls.Select(c => c.Id).Distinct().Count());
        Assert.True(ComplianceEngine.IsKnown("asset-001"));
        Assert.False(ComplianceEngine.IsKnown("NOPE"));
    }

    [Fact]
    public void Options_validate()
    {
        Assert.Empty(new ComplianceOptions().Validate());
        Assert.False(new ComplianceOptions().Enabled);
        Assert.NotEmpty(new ComplianceOptions { InventoryStaleDays = 0 }.Validate());
        Assert.NotEmpty(new ComplianceOptions { MaxAssets = 10 }.Validate());
        Assert.NotEmpty(new ComplianceOptions { SnapshotInterval = TimeSpan.FromMinutes(1) }.Validate());
        Assert.Empty(new ComplianceOptions { SnapshotInterval = TimeSpan.FromHours(24) }.Validate());
    }
}
