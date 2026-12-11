using Atm360.AssetManagement;
using Atm360.Inventory;

namespace Atm360.FirmwareManagement.Tests;

public class BaselineTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static BaselineService Svc() => new(new InMemoryBaselineStore(), TimeProvider.System);

    private static Asset A(FleetVendor v = FleetVendor.Ncr, string bank = "B", string region = "R", string model = "SelfServ 84") => new()
    {
        Id = Guid.NewGuid(), BankCode = bank, RegionCode = region, AssetTag = "TAG" + Guid.NewGuid().ToString("N")[..6], Vendor = v, Model = model, SerialNumber = "S", CreatedUtc = T0, CreatedBy = "t", ModifiedUtc = T0, State = AssetState.Active,
    };

    private static SoftwareRecord Sw(Asset a, SoftwareKind k, string name, string? v) => new(a.Id, k, name, v, T0, T0, null);

    private static async Task<ConfigBaseline> Approved(BaselineService s, BaselineScope scope, params BaselineRule[] rules)
    {
        var b = (await s.CreateAsync("B-" + Guid.NewGuid().ToString("N")[..6], scope, rules, "alice", Ct)).Value!;
        return (await s.ApproveAsync(b.Id, b.Revision, "bob", Ct)).Value!;
    }

    [Fact]
    public async Task Create_validates_rules()
    {
        var s = Svc();
        var bad = new[] { new BaselineRule(RuleKind.SoftwareVersion, "NoSuchKind|X", RuleOp.AtLeast, "1.0"), new BaselineRule(RuleKind.FirmwareVersion, "ReceiptPrinter|bad;", RuleOp.Exactly, "1"), new BaselineRule(RuleKind.SoftwareVersion, "Bios|BIOS", RuleOp.AtLeast, "none") };
        var r = await s.CreateAsync("x", new BaselineScope(), bad, "alice", Ct);
        Assert.Equal(FleetError.Invalid, r.Error);
        Assert.Equal(FleetError.Invalid, (await s.CreateAsync("x", new BaselineScope(), [], "alice", Ct)).Error);
    }

    [Fact]
    public async Task Baseline_names_are_unique_and_approval_needs_a_second_person()
    {
        var s = Svc();
        var rule = new BaselineRule(RuleKind.SoftwareVersion, "Bios|BIOS AMI", RuleOp.AtLeast, "2.1");
        var b = (await s.CreateAsync("Standard", new BaselineScope(), [rule], "alice", Ct)).Value!;
        Assert.Equal(FleetError.Duplicate, (await s.CreateAsync("standard", new BaselineScope(), [rule], "alice", Ct)).Error);
        Assert.Equal(FleetError.NeedsApproval, (await s.ApproveAsync(b.Id, b.Revision, "Alice", Ct)).Error);
        var ok = await s.ApproveAsync(b.Id, b.Revision, "bob", Ct);
        Assert.Equal(ReleaseStatus.Approved, ok.Value!.Status);
        Assert.Equal(FleetError.NotAllowed, (await s.ApproveAsync(b.Id, ok.Value.Revision, "carol", Ct)).Error);
        Assert.Equal(ReleaseStatus.Deprecated, (await s.RetireAsync(b.Id, ok.Value.Revision, Ct)).Value!.Status);
    }

    [Fact]
    public async Task Software_rules_judge_compliant_drifted_and_not_reported()
    {
        var s = Svc();
        var a = A();
        var b = await Approved(s, new BaselineScope(),
            new BaselineRule(RuleKind.SoftwareVersion, "Bios|BIOS AMI", RuleOp.AtLeast, "2.10"),
            new BaselineRule(RuleKind.SoftwareVersion, "XfsManager|XFS Manager", RuleOp.Exactly, "3.40"),
            new BaselineRule(RuleKind.SoftwareVersion, "OperatingSystem|OperatingSystem", RuleOp.OneOf, "Windows 10 IoT, Windows 11 IoT"),
            new BaselineRule(RuleKind.SoftwareVersion, "Agent|ATM360 Agent", RuleOp.AtMost, "1.0"));
        var sw = new[] { Sw(a, SoftwareKind.Bios, "BIOS AMI", "2.9"), Sw(a, SoftwareKind.XfsManager, "XFS Manager", "3.40"), Sw(a, SoftwareKind.OperatingSystem, "OperatingSystem", "windows 11 iot") };
        var r = DriftEvaluator.Evaluate(a, [], sw, [b]);
        Assert.Equal(DriftStatus.Drifted, r.Single(x => x.Rule.Subject.StartsWith("Bios", StringComparison.Ordinal)).Status);
        Assert.Equal(DriftStatus.Compliant, r.Single(x => x.Rule.Subject.StartsWith("XfsManager", StringComparison.Ordinal)).Status);
        Assert.Equal(DriftStatus.Compliant, r.Single(x => x.Rule.Subject.StartsWith("OperatingSystem", StringComparison.Ordinal)).Status);
        Assert.Equal(DriftStatus.NotReported, r.Single(x => x.Rule.Subject.StartsWith("Agent", StringComparison.Ordinal)).Status);
    }

    [Fact]
    public async Task Firmware_rules_check_every_matching_part()
    {
        var s = Svc();
        var a = A();
        var b = await Approved(s, new BaselineScope(), new BaselineRule(RuleKind.FirmwareVersion, "ReceiptPrinter|*", RuleOp.AtLeast, "2.0", Severity.Major));
        HardwareComponentRecord P(string name, string? fw) => new(a.Id, ComponentClass.ReceiptPrinter, name, "M", "Model", "S", fw, T0, T0, null);
        var r = DriftEvaluator.Evaluate(a, [P("P1", "2.5"), P("P2", "1.9"), P("P3", null)], [], [b]);
        Assert.Equal(3, r.Count);
        Assert.Equal(DriftStatus.Compliant, r.Single(x => x.Item.EndsWith("P1", StringComparison.Ordinal)).Status);
        Assert.Equal(DriftStatus.Drifted, r.Single(x => x.Item.EndsWith("P2", StringComparison.Ordinal)).Status);
        Assert.Equal(DriftStatus.NotReported, r.Single(x => x.Item.EndsWith("P3", StringComparison.Ordinal)).Status);
        Assert.Equal(DriftStatus.NotReported, Assert.Single(DriftEvaluator.Evaluate(a, [], [], [b])).Status);
    }

    [Fact]
    public async Task Only_approved_baselines_in_scope_apply()
    {
        var s = Svc();
        var rule = new BaselineRule(RuleKind.SoftwareVersion, "Bios|BIOS", RuleOp.AtLeast, "1");
        var draft = (await s.CreateAsync("Draft", new BaselineScope(), [rule], "alice", Ct)).Value!;
        var oki = await Approved(s, new BaselineScope(Vendor: FleetVendor.Oki), rule);
        var north = await Approved(s, new BaselineScope(RegionCode: "north"), rule);
        var model = await Approved(s, new BaselineScope(ModelPattern: "SelfServ*"), rule);
        var a = A(region: "North");
        var r = DriftEvaluator.Evaluate(a, [], [], [draft, oki, north, model]);
        Assert.Equal(new[] { north.Id, model.Id }.OrderBy(x => x), r.Select(x => x.BaselineId).OrderBy(x => x));
    }

    [Fact]
    public async Task Retired_baselines_stop_applying()
    {
        var s = Svc();
        var b = await Approved(s, new BaselineScope(), new BaselineRule(RuleKind.SoftwareVersion, "Bios|BIOS", RuleOp.AtLeast, "1"));
        var retired = (await s.RetireAsync(b.Id, b.Revision, Ct)).Value!;
        Assert.Empty(DriftEvaluator.Evaluate(A(), [], [], [retired]));
    }
}
