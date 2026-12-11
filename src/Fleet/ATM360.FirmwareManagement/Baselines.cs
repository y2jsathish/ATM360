using Atm360.AssetManagement;
using Atm360.Inventory;

namespace Atm360.FirmwareManagement;

public enum RuleKind : byte
{
    /// <summary>Subject is <c>{SoftwareKind}|{Name}</c>, for example <c>XfsManager|XFS Manager</c>.</summary>
    SoftwareVersion = 1,

    /// <summary>Subject is <c>{ComponentClass}|{ModelPattern}</c>, for example <c>ReceiptPrinter|*</c>.</summary>
    FirmwareVersion = 2,
}

public enum RuleOp : byte
{
    Exactly = 1,
    AtLeast = 2,
    AtMost = 3,
    OneOf = 4,
}

public enum Severity : byte
{
    Info = 1,
    Warning = 2,
    Major = 3,
    Critical = 4,
}

public sealed record BaselineRule(RuleKind Kind, string Subject, RuleOp Op, string Expected, Severity Severity = Severity.Warning);

/// <summary>Which assets a baseline covers. Null means any. Every set field must match.</summary>
public sealed record BaselineScope(string? BankCode = null, string? RegionCode = null, FleetVendor? Vendor = null, string? ModelPattern = null)
{
    public bool Covers(Asset a) =>
        (BankCode is null || string.Equals(BankCode, a.BankCode, StringComparison.OrdinalIgnoreCase))
        && (RegionCode is null || string.Equals(RegionCode, a.RegionCode, StringComparison.OrdinalIgnoreCase))
        && (Vendor is null || Vendor == a.Vendor)
        && (ModelPattern is null || Patterns.IsMatch(ModelPattern, a.Model));
}

/// <summary>A named, versioned statement of what software and firmware versions assets in a scope should have. It never carries a setting that could touch money or customers.</summary>
public sealed record ConfigBaseline
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required BaselineScope Scope { get; init; }

    public required IReadOnlyList<BaselineRule> Rules { get; init; }

    public ReleaseStatus Status { get; init; } = ReleaseStatus.Draft;

    public required string CreatedBy { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public string? ApprovedBy { get; init; }

    public DateTimeOffset? ApprovedUtc { get; init; }

    public long Revision { get; init; } = 1;
}

public interface IBaselineStore
{
    Task<ConfigBaseline?> GetAsync(Guid id, CancellationToken ct);

    Task<bool> AddAsync(ConfigBaseline b, CancellationToken ct);

    /// <summary>False when the stored revision is not the expected one.</summary>
    Task<bool> ReplaceAsync(ConfigBaseline b, long expectedRevision, CancellationToken ct);

    Task<IReadOnlyList<ConfigBaseline>> ListAsync(ReleaseStatus? status, CancellationToken ct);
}

public sealed class InMemoryBaselineStore : IBaselineStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, ConfigBaseline> _all = [];

    public Task<ConfigBaseline?> GetAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_all.GetValueOrDefault(id));
        }
    }

    public Task<bool> AddAsync(ConfigBaseline b, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_all.Values.Any(o => string.Equals(o.Name, b.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult(false);
            }

            _all[b.Id] = b;
            return Task.FromResult(true);
        }
    }

    public Task<bool> ReplaceAsync(ConfigBaseline b, long expectedRevision, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_all.TryGetValue(b.Id, out var cur) || cur.Revision != expectedRevision)
            {
                return Task.FromResult(false);
            }

            _all[b.Id] = b;
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<ConfigBaseline>> ListAsync(ReleaseStatus? status, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<ConfigBaseline> r = [.. _all.Values.Where(b => status is null || b.Status == status).OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase)];
            return Task.FromResult(r);
        }
    }
}

public sealed class BaselineService(IBaselineStore store, TimeProvider time)
{
    public static IEnumerable<string> ValidateRule(BaselineRule r)
    {
        if (!Enum.IsDefined(r.Kind) || !Enum.IsDefined(r.Op) || !Enum.IsDefined(r.Severity))
        {
            yield return "Rule kind, comparison or severity is not recognised.";
            yield break;
        }

        var parts = (r.Subject ?? string.Empty).Split('|');
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[1]))
        {
            yield return $"Rule subject '{r.Subject}' must look like 'Kind|Name' or 'Class|ModelPattern'.";
        }
        else if (r.Kind == RuleKind.SoftwareVersion ? !Enum.TryParse<SoftwareKind>(parts[0], true, out _) : !Enum.TryParse<ComponentClass>(parts[0], true, out _))
        {
            yield return $"Rule subject '{r.Subject}' starts with an unknown {(r.Kind == RuleKind.SoftwareVersion ? "software kind" : "component class")}.";
        }
        else if (r.Kind == RuleKind.FirmwareVersion && !Patterns.IsValid(parts[1]))
        {
            yield return $"Rule subject '{r.Subject}' has an invalid model pattern.";
        }

        if (string.IsNullOrWhiteSpace(r.Expected) || r.Expected.Length > 200)
        {
            yield return "Rule expected value is required and at most 200 characters.";
        }
        else if (r.Op != RuleOp.OneOf && r.Op != RuleOp.Exactly && !InventorySummary.HasNumber(r.Expected))
        {
            yield return "AtLeast and AtMost need an expected version that contains a number.";
        }
    }

    public async Task<FleetResult<ConfigBaseline>> CreateAsync(string name, BaselineScope scope, IReadOnlyList<BaselineRule> rules, string actor, CancellationToken ct)
    {
        var errors = new List<string?> { AssetValidation.CheckText(name, "Name", 100, true), AssetValidation.CheckText(actor, "actor", 128, true) }.OfType<string>().ToList();
        if (rules.Count is 0 or > 200)
        {
            errors.Add("A baseline needs between 1 and 200 rules.");
        }

        errors.AddRange(rules.SelectMany(ValidateRule));
        if (scope.ModelPattern is not null && !Patterns.IsValid(scope.ModelPattern))
        {
            errors.Add("Scope model pattern is invalid.");
        }

        if (errors.Count > 0)
        {
            return FleetResult<ConfigBaseline>.Fail(FleetError.Invalid, string.Join(" ", errors));
        }

        var b = new ConfigBaseline { Id = Guid.NewGuid(), Name = name.Trim(), Scope = scope, Rules = rules, CreatedBy = actor.Trim(), CreatedUtc = time.GetUtcNow() };
        return await store.AddAsync(b, ct) ? FleetResult<ConfigBaseline>.Success(b) : FleetResult<ConfigBaseline>.Fail(FleetError.Duplicate, "A baseline with this name already exists.");
    }

    /// <summary>Draft to Approved by a different person than the creator. Rules cannot be edited after creation; make a new baseline.</summary>
    public async Task<FleetResult<ConfigBaseline>> ApproveAsync(Guid id, long expectedRevision, string approver, CancellationToken ct)
    {
        var cur = await store.GetAsync(id, ct);
        if (cur is null)
        {
            return FleetResult<ConfigBaseline>.Fail(FleetError.NotFound, "Baseline not found.");
        }

        if (AssetValidation.CheckText(approver, "approver", 128, true) is { } e)
        {
            return FleetResult<ConfigBaseline>.Fail(FleetError.Invalid, e);
        }

        if (cur.Status != ReleaseStatus.Draft)
        {
            return FleetResult<ConfigBaseline>.Fail(FleetError.NotAllowed, $"Only a Draft can be approved; this one is {cur.Status}.");
        }

        if (string.Equals(cur.CreatedBy, approver.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return FleetResult<ConfigBaseline>.Fail(FleetError.NeedsApproval, "A baseline must be approved by someone other than its creator.");
        }

        return await Save(cur with { Status = ReleaseStatus.Approved, ApprovedBy = approver.Trim(), ApprovedUtc = time.GetUtcNow(), Revision = cur.Revision + 1 }, expectedRevision, ct);
    }

    public async Task<FleetResult<ConfigBaseline>> RetireAsync(Guid id, long expectedRevision, CancellationToken ct)
    {
        var cur = await store.GetAsync(id, ct);
        if (cur is null)
        {
            return FleetResult<ConfigBaseline>.Fail(FleetError.NotFound, "Baseline not found.");
        }

        return cur.Status == ReleaseStatus.Approved
            ? await Save(cur with { Status = ReleaseStatus.Deprecated, Revision = cur.Revision + 1 }, expectedRevision, ct)
            : FleetResult<ConfigBaseline>.Fail(FleetError.NotAllowed, "Only an Approved baseline can be retired.");
    }

    public Task<ConfigBaseline?> GetAsync(Guid id, CancellationToken ct) => store.GetAsync(id, ct);

    public Task<IReadOnlyList<ConfigBaseline>> ListAsync(ReleaseStatus? status, CancellationToken ct) => store.ListAsync(status, ct);

    private async Task<FleetResult<ConfigBaseline>> Save(ConfigBaseline next, long expectedRevision, CancellationToken ct) =>
        await store.ReplaceAsync(next, expectedRevision, ct) ? FleetResult<ConfigBaseline>.Success(next) : FleetResult<ConfigBaseline>.Fail(FleetError.Conflict, "The baseline was changed by someone else, or no longer exists.");
}

public enum DriftStatus
{
    Compliant,
    Drifted,

    /// <summary>The item the rule is about was not reported (no such software, or no matching part).</summary>
    NotReported,
}

public sealed record DriftResult(Guid AssetId, Guid BaselineId, string BaselineName, BaselineRule Rule, string Item, DriftStatus Status, string? Actual);

/// <summary>Evaluates approved baselines against current inventory. Pure.</summary>
public static class DriftEvaluator
{
    public static IReadOnlyList<DriftResult> Evaluate(Asset asset, IReadOnlyList<HardwareComponentRecord> hardware, IReadOnlyList<SoftwareRecord> software, IEnumerable<ConfigBaseline> baselines)
    {
        var results = new List<DriftResult>();
        foreach (var b in baselines.Where(b => b.Status == ReleaseStatus.Approved && b.Scope.Covers(asset)))
        {
            foreach (var rule in b.Rules)
            {
                var parts = rule.Subject.Split('|');
                if (parts.Length != 2)
                {
                    continue;
                }

                if (rule.Kind == RuleKind.SoftwareVersion && Enum.TryParse<SoftwareKind>(parts[0], true, out var kind))
                {
                    var item = software.FirstOrDefault(s => s.IsCurrent && s.Kind == kind && string.Equals(s.Name, parts[1], StringComparison.OrdinalIgnoreCase));
                    results.Add(item is null ? NotReported(asset, b, rule, rule.Subject) : Judge(asset, b, rule, rule.Subject, item.Version));
                }
                else if (rule.Kind == RuleKind.FirmwareVersion && Enum.TryParse<ComponentClass>(parts[0], true, out var cls))
                {
                    var parts2 = hardware.Where(h => h.IsCurrent && h.Class == cls && Patterns.IsMatch(parts[1], h.Model)).ToList();
                    if (parts2.Count == 0)
                    {
                        results.Add(NotReported(asset, b, rule, rule.Subject));
                    }

                    results.AddRange(parts2.Select(h => Judge(asset, b, rule, $"{h.Class} {h.LogicalName}", h.FirmwareVersion)));
                }
            }
        }

        return results;
    }

    private static DriftResult NotReported(Asset a, ConfigBaseline b, BaselineRule r, string item) => new(a.Id, b.Id, b.Name, r, item, DriftStatus.NotReported, null);

    private static DriftResult Judge(Asset a, ConfigBaseline b, BaselineRule r, string item, string? actual)
    {
        if (string.IsNullOrWhiteSpace(actual))
        {
            return new DriftResult(a.Id, b.Id, b.Name, r, item, DriftStatus.NotReported, null);
        }

        var ok = r.Op switch
        {
            RuleOp.Exactly => string.Equals(actual.Trim(), r.Expected.Trim(), StringComparison.OrdinalIgnoreCase) || InventorySummary.CompareVersions(actual, r.Expected) == 0 && InventorySummary.HasNumber(actual),
            RuleOp.AtLeast => InventorySummary.HasNumber(actual) && InventorySummary.CompareVersions(actual, r.Expected) >= 0,
            RuleOp.AtMost => InventorySummary.HasNumber(actual) && InventorySummary.CompareVersions(actual, r.Expected) <= 0,
            RuleOp.OneOf => r.Expected.Split(',').Select(x => x.Trim()).Any(x => string.Equals(x, actual.Trim(), StringComparison.OrdinalIgnoreCase)),
            _ => false,
        };
        return new DriftResult(a.Id, b.Id, b.Name, r, item, ok ? DriftStatus.Compliant : DriftStatus.Drifted, actual);
    }
}
