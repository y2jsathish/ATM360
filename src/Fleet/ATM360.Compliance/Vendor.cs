using Atm360.AssetManagement;
using Atm360.Provisioning;

namespace Atm360.Compliance;

/// <summary>Business contact and escalation details for a vendor. Not a place for credentials: keep logins and keys out of the free-text fields by policy.</summary>
public sealed record VendorProfile(FleetVendor Vendor, string DisplayName, string? SupportContact, string? SupportPhone, string? SupportUrl, string? EscalationNote, string UpdatedBy, DateTimeOffset UpdatedUtc, long Revision = 1);

/// <summary>When a model stops being sold and supported. The pattern matches the asset's model text; <c>*</c> is the only wildcard.</summary>
public sealed record ModelLifecycle
{
    public required Guid Id { get; init; }

    public long Seq { get; init; }

    public required FleetVendor Vendor { get; init; }

    public required string ModelPattern { get; init; }

    public DateTimeOffset? EndOfSaleUtc { get; init; }

    public DateTimeOffset? EndOfSupportUtc { get; init; }

    public string? Notes { get; init; }

    public required string UpdatedBy { get; init; }

    public required DateTimeOffset UpdatedUtc { get; init; }

    public long Revision { get; init; } = 1;
}

/// <summary>A support or maintenance contract with a vendor for one bank. The reference is the bank's own contract number, not a copy of the contract.</summary>
public sealed record SupportContract
{
    public required Guid Id { get; init; }

    public long Seq { get; init; }

    public required FleetVendor Vendor { get; init; }

    public required string BankCode { get; init; }

    public required string ContractRef { get; init; }

    public string? Description { get; init; }

    public required DateTimeOffset StartUtc { get; init; }

    public required DateTimeOffset EndUtc { get; init; }

    public required string CreatedBy { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public string? CancelledBy { get; init; }

    public DateTimeOffset? CancelledUtc { get; init; }

    public long Revision { get; init; } = 1;

    public bool IsActive(DateTimeOffset now) => CancelledBy is null && StartUtc <= now && EndUtc > now;
}

public sealed record VendorSummary(FleetVendor Vendor, string DisplayName, int Assets, int Supported, int EndOfSale, int EndOfSupport, int Unknown, int ActiveContracts, int ContractsExpiringSoon, IReadOnlyList<ModelGroup> Models);

public sealed record ModelGroup(string Model, int Assets, ModelSupport Support);

public interface IVendorStore
{
    Task<IReadOnlyList<VendorProfile>> ProfilesAsync(CancellationToken ct);

    /// <summary>Creates when <paramref name="expectedRevision"/> is 0 (Duplicate if it exists), otherwise replaces conditionally.</summary>
    Task<CaseStoreOutcome> SaveProfileAsync(VendorProfile p, long expectedRevision, CancellationToken ct);

    Task<IReadOnlyList<ModelLifecycle>> ModelsAsync(FleetVendor? vendor, CancellationToken ct);

    Task<ModelLifecycle?> GetModelAsync(Guid id, CancellationToken ct);

    Task<ModelLifecycle?> FindModelAsync(FleetVendor vendor, string pattern, CancellationToken ct);

    /// <summary>Creates when <paramref name="expectedRevision"/> is 0 (Duplicate if the vendor and pattern exist), otherwise replaces conditionally.</summary>
    Task<CaseStoreOutcome> SaveModelAsync(ModelLifecycle m, long expectedRevision, CancellationToken ct);

    Task<IReadOnlyList<SupportContract>> ContractsAsync(FleetVendor? vendor, string? bank, CancellationToken ct);

    Task<SupportContract?> GetContractAsync(Guid id, CancellationToken ct);

    Task<CaseStoreOutcome> AddContractAsync(SupportContract c, CancellationToken ct);

    Task<CaseStoreOutcome> ReplaceContractAsync(SupportContract c, long expectedRevision, CancellationToken ct);
}

public sealed class InMemoryVendorStore : IVendorStore
{
    private readonly object _gate = new();
    private readonly Dictionary<FleetVendor, VendorProfile> _profiles = [];
    private readonly Dictionary<Guid, ModelLifecycle> _models = [];
    private readonly Dictionary<Guid, SupportContract> _contracts = [];
    private long _seq;

    public Task<IReadOnlyList<VendorProfile>> ProfilesAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<VendorProfile> r = [.. _profiles.Values.OrderBy(p => p.Vendor)];
            return Task.FromResult(r);
        }
    }

    public Task<CaseStoreOutcome> SaveProfileAsync(VendorProfile p, long expectedRevision, CancellationToken ct)
    {
        lock (_gate)
        {
            var has = _profiles.TryGetValue(p.Vendor, out var cur);
            if (expectedRevision == 0)
            {
                if (has)
                {
                    return Task.FromResult(CaseStoreOutcome.Duplicate);
                }
            }
            else if (!has || cur!.Revision != expectedRevision)
            {
                return Task.FromResult(has ? CaseStoreOutcome.VersionConflict : CaseStoreOutcome.NotFound);
            }

            _profiles[p.Vendor] = p;
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }

    public Task<IReadOnlyList<ModelLifecycle>> ModelsAsync(FleetVendor? vendor, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<ModelLifecycle> r = [.. _models.Values.Where(m => vendor is null || m.Vendor == vendor).OrderBy(m => m.Vendor).ThenBy(m => m.ModelPattern, StringComparer.OrdinalIgnoreCase)];
            return Task.FromResult(r);
        }
    }

    public Task<ModelLifecycle?> GetModelAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_models.GetValueOrDefault(id));
        }
    }

    public Task<ModelLifecycle?> FindModelAsync(FleetVendor vendor, string pattern, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_models.Values.FirstOrDefault(m => m.Vendor == vendor && string.Equals(m.ModelPattern, pattern, StringComparison.OrdinalIgnoreCase)));
        }
    }

    public Task<CaseStoreOutcome> SaveModelAsync(ModelLifecycle m, long expectedRevision, CancellationToken ct)
    {
        lock (_gate)
        {
            if (expectedRevision == 0)
            {
                if (_models.Values.Any(x => x.Vendor == m.Vendor && string.Equals(x.ModelPattern, m.ModelPattern, StringComparison.OrdinalIgnoreCase)))
                {
                    return Task.FromResult(CaseStoreOutcome.Duplicate);
                }

                _models[m.Id] = m with { Seq = ++_seq };
                return Task.FromResult(CaseStoreOutcome.Ok);
            }

            if (!_models.TryGetValue(m.Id, out var cur))
            {
                return Task.FromResult(CaseStoreOutcome.NotFound);
            }

            if (cur.Revision != expectedRevision)
            {
                return Task.FromResult(CaseStoreOutcome.VersionConflict);
            }

            _models[m.Id] = m with { Seq = cur.Seq };
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }

    public Task<IReadOnlyList<SupportContract>> ContractsAsync(FleetVendor? vendor, string? bank, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<SupportContract> r = [.. _contracts.Values.Where(c => (vendor is null || c.Vendor == vendor) && (bank is null || string.Equals(c.BankCode, bank, StringComparison.OrdinalIgnoreCase))).OrderBy(c => c.Seq)];
            return Task.FromResult(r);
        }
    }

    public Task<SupportContract?> GetContractAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_contracts.GetValueOrDefault(id));
        }
    }

    public Task<CaseStoreOutcome> AddContractAsync(SupportContract c, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_contracts.Values.Any(x => x.Vendor == c.Vendor && string.Equals(x.BankCode, c.BankCode, StringComparison.OrdinalIgnoreCase) && string.Equals(x.ContractRef, c.ContractRef, StringComparison.OrdinalIgnoreCase)))
            {
                return Task.FromResult(CaseStoreOutcome.Duplicate);
            }

            _contracts[c.Id] = c with { Seq = ++_seq };
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }

    public Task<CaseStoreOutcome> ReplaceContractAsync(SupportContract c, long expectedRevision, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_contracts.TryGetValue(c.Id, out var cur))
            {
                return Task.FromResult(CaseStoreOutcome.NotFound);
            }

            if (cur.Revision != expectedRevision)
            {
                return Task.FromResult(CaseStoreOutcome.VersionConflict);
            }

            _contracts[c.Id] = c with { Seq = cur.Seq };
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }
}

/// <summary>
/// Vendor profiles, model support dates and support contracts. Vendor and model data is shared reference data: changing it needs an all-bank scope. Contracts belong to a bank and follow the bank scope.
/// Everything is a record kept by people; nothing here talks to a vendor or a terminal.
/// </summary>
public sealed class VendorService(IVendorStore store, ComplianceOptions options, TimeProvider time)
{
    public static readonly IReadOnlyList<FleetVendor> Vendors = [FleetVendor.DieboldNixdorf, FleetVendor.Ncr, FleetVendor.Hyosung, FleetVendor.Grg, FleetVendor.Oki, FleetVendor.GenericXfs];

    private static string DefaultName(FleetVendor v) => v switch
    {
        FleetVendor.DieboldNixdorf => "Diebold Nixdorf",
        FleetVendor.Ncr => "NCR",
        FleetVendor.Hyosung => "Hyosung",
        FleetVendor.Grg => "GRG",
        FleetVendor.Oki => "OKI",
        _ => "Generic XFS",
    };

    /// <summary>Every supported vendor, with the saved details where there are any.</summary>
    public async Task<IReadOnlyList<VendorProfile>> ProfilesAsync(CancellationToken ct)
    {
        var saved = (await store.ProfilesAsync(ct)).ToDictionary(p => p.Vendor);
        return [.. Vendors.Select(v => saved.GetValueOrDefault(v) ?? new VendorProfile(v, DefaultName(v), null, null, null, null, "system", DateTimeOffset.UnixEpoch, 0))];
    }

    public async Task<FleetResult<VendorProfile>> SaveProfileAsync(FleetVendor vendor, string displayName, string? contact, string? phone, string? url, string? escalation, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            return FleetResult<VendorProfile>.Fail(FleetError.Disabled, "Compliance and vendor management are not enabled.");
        }

        if (!Vendors.Contains(vendor))
        {
            return FleetResult<VendorProfile>.Fail(FleetError.Invalid, "Unknown vendor.");
        }

        if (scope.Banks is not null)
        {
            return FleetResult<VendorProfile>.Fail(FleetError.NotAllowed, "Vendor details are shared by every bank and need an all-bank scope to change.");
        }

        var text = AssetValidation.CheckText(actor, "actor", 128, true) ?? AssetValidation.CheckText(displayName, "DisplayName", 100, true) ?? AssetValidation.CheckText(contact, "SupportContact", 200, false)
            ?? AssetValidation.CheckText(phone, "SupportPhone", 40, false) ?? AssetValidation.CheckText(url, "SupportUrl", 300, false) ?? AssetValidation.CheckText(escalation, "EscalationNote", 500, false);
        if (text is not null)
        {
            return FleetResult<VendorProfile>.Fail(FleetError.Invalid, text);
        }

        if (!string.IsNullOrWhiteSpace(url) && !url.Trim().StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return FleetResult<VendorProfile>.Fail(FleetError.Invalid, "SupportUrl must start with https://.");
        }

        var p = new VendorProfile(vendor, displayName.Trim(), Clean(contact), Clean(phone), Clean(url), Clean(escalation), actor.Trim(), time.GetUtcNow(), expectedRevision + 1);
        return await store.SaveProfileAsync(p, expectedRevision, ct) switch
        {
            CaseStoreOutcome.Ok => FleetResult<VendorProfile>.Success(p),
            CaseStoreOutcome.Duplicate => FleetResult<VendorProfile>.Fail(FleetError.Conflict, "Details already exist for this vendor. Reload and send their revision."),
            _ => FleetResult<VendorProfile>.Fail(FleetError.Conflict, "The vendor details were changed by someone else. Reload and try again."),
        };
    }

    public Task<IReadOnlyList<ModelLifecycle>> ModelsAsync(FleetVendor? vendor, CancellationToken ct) => store.ModelsAsync(vendor, ct);

    /// <summary>Records or changes the support dates for a model pattern. Use revision 0 to create and the current revision to change (the id comes from the existing record).</summary>
    public async Task<FleetResult<ModelLifecycle>> SaveModelAsync(Guid? id, FleetVendor vendor, string pattern, DateTimeOffset? endOfSale, DateTimeOffset? endOfSupport, string? notes, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            return FleetResult<ModelLifecycle>.Fail(FleetError.Disabled, "Compliance and vendor management are not enabled.");
        }

        if (scope.Banks is not null)
        {
            return FleetResult<ModelLifecycle>.Fail(FleetError.NotAllowed, "Model support dates are shared by every bank and need an all-bank scope to change.");
        }

        var text = AssetValidation.CheckText(actor, "actor", 128, true) ?? AssetValidation.CheckText(pattern, "ModelPattern", 100, true) ?? AssetValidation.CheckText(notes, "Notes", 500, false);
        if (text is not null || !Vendors.Contains(vendor))
        {
            return FleetResult<ModelLifecycle>.Fail(FleetError.Invalid, text ?? "Unknown vendor.");
        }

        if (endOfSale is null && endOfSupport is null)
        {
            return FleetResult<ModelLifecycle>.Fail(FleetError.Invalid, "Give an end-of-sale or end-of-support date.");
        }

        if (endOfSale is { } s && endOfSupport is { } e && e < s)
        {
            return FleetResult<ModelLifecycle>.Fail(FleetError.Invalid, "End of support must not be before end of sale.");
        }

        var m = new ModelLifecycle { Id = id ?? Guid.NewGuid(), Vendor = vendor, ModelPattern = pattern.Trim(), EndOfSaleUtc = endOfSale, EndOfSupportUtc = endOfSupport, Notes = Clean(notes), UpdatedBy = actor.Trim(), UpdatedUtc = time.GetUtcNow(), Revision = expectedRevision + 1 };
        return await store.SaveModelAsync(m, expectedRevision, ct) switch
        {
            CaseStoreOutcome.Ok => FleetResult<ModelLifecycle>.Success(m),
            CaseStoreOutcome.Duplicate => FleetResult<ModelLifecycle>.Fail(FleetError.Duplicate, "That vendor and model pattern already has dates."),
            CaseStoreOutcome.NotFound => FleetResult<ModelLifecycle>.Fail(FleetError.NotFound, "Model entry not found."),
            _ => FleetResult<ModelLifecycle>.Fail(FleetError.Conflict, "The entry was changed by someone else. Reload and try again."),
        };
    }

    /// <summary>The most specific entry for the asset's vendor and model decides: the one with the longest non-wildcard text.</summary>
    public static ModelSupport SupportFor(Asset a, IEnumerable<ModelLifecycle> models, DateTimeOffset now)
    {
        var best = ModelFor(a, models);
        if (best is null)
        {
            return ModelSupport.Unknown;
        }

        return best.EndOfSupportUtc is { } es && es <= now ? ModelSupport.EndOfSupport : best.EndOfSaleUtc is { } eos && eos <= now ? ModelSupport.EndOfSale : ModelSupport.Supported;
    }

    /// <summary>The entry that decides for this asset (the longest non-wildcard match for its vendor and model), or null.</summary>
    public static ModelLifecycle? ModelFor(Asset a, IEnumerable<ModelLifecycle> models) =>
        models.Where(m => m.Vendor == a.Vendor && Matches(m.ModelPattern, a.Model)).OrderByDescending(m => m.ModelPattern.Replace("*", string.Empty, StringComparison.Ordinal).Length).FirstOrDefault();

    public static bool Matches(string pattern, string model)
    {
        var parts = pattern.Trim().Split('*');
        var pos = 0;
        var text = model.Trim();
        for (var i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            if (p.Length == 0)
            {
                continue;
            }

            var idx = text.IndexOf(p, pos, StringComparison.OrdinalIgnoreCase);
            if (idx < 0 || (i == 0 && idx != 0))
            {
                return false;
            }

            pos = idx + p.Length;
        }

        return parts[^1].Length == 0 || text.EndsWith(parts[^1], StringComparison.OrdinalIgnoreCase);
    }

    public async Task<FleetResult<SupportContract>> AddContractAsync(FleetVendor vendor, string bank, string contractRef, string? description, DateTimeOffset start, DateTimeOffset end, string actor, FleetScope scope, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            return FleetResult<SupportContract>.Fail(FleetError.Disabled, "Compliance and vendor management are not enabled.");
        }

        var text = AssetValidation.CheckText(actor, "actor", 128, true) ?? AssetValidation.CheckText(bank, "BankCode", 20, true) ?? AssetValidation.CheckText(contractRef, "ContractRef", 100, true) ?? AssetValidation.CheckText(description, "Description", 300, false);
        if (text is not null || !Vendors.Contains(vendor))
        {
            return FleetResult<SupportContract>.Fail(FleetError.Invalid, text ?? "Unknown vendor.");
        }

        if (end <= start)
        {
            return FleetResult<SupportContract>.Fail(FleetError.Invalid, "The contract must end after it starts.");
        }

        var b = bank.Trim().ToUpperInvariant();
        if (scope.Banks is not null && !scope.Banks.Contains(b, StringComparer.OrdinalIgnoreCase))
        {
            return FleetResult<SupportContract>.Fail(FleetError.NotAllowed, "The bank is outside your scope.");
        }

        var c = new SupportContract { Id = Guid.NewGuid(), Vendor = vendor, BankCode = b, ContractRef = contractRef.Trim(), Description = Clean(description), StartUtc = start, EndUtc = end, CreatedBy = actor.Trim(), CreatedUtc = time.GetUtcNow() };
        return await store.AddContractAsync(c, ct) == CaseStoreOutcome.Ok ? FleetResult<SupportContract>.Success(c) : FleetResult<SupportContract>.Fail(FleetError.Duplicate, "That contract reference already exists for this vendor and bank.");
    }

    public async Task<IReadOnlyList<SupportContract>> ContractsAsync(FleetVendor? vendor, string? bank, FleetScope scope, CancellationToken ct) =>
        [.. (await store.ContractsAsync(vendor, bank?.ToUpperInvariant(), ct)).Where(c => scope.Banks is null || scope.Banks.Contains(c.BankCode, StringComparer.OrdinalIgnoreCase))];

    public async Task<FleetResult<SupportContract>> CancelContractAsync(Guid id, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        var c = await store.GetContractAsync(id, ct);
        if (c is null || (scope.Banks is not null && !scope.Banks.Contains(c.BankCode, StringComparer.OrdinalIgnoreCase)))
        {
            return FleetResult<SupportContract>.Fail(FleetError.NotFound, "Contract not found.");
        }

        if (AssetValidation.CheckText(actor, "actor", 128, true) is { } e)
        {
            return FleetResult<SupportContract>.Fail(FleetError.Invalid, e);
        }

        if (c.CancelledBy is not null)
        {
            return FleetResult<SupportContract>.Fail(FleetError.NotAllowed, "Already cancelled.");
        }

        var next = c with { CancelledBy = actor.Trim(), CancelledUtc = time.GetUtcNow(), Revision = c.Revision + 1 };
        return await store.ReplaceContractAsync(next, expectedRevision, ct) switch
        {
            CaseStoreOutcome.Ok => FleetResult<SupportContract>.Success(next),
            CaseStoreOutcome.NotFound => FleetResult<SupportContract>.Fail(FleetError.NotFound, "Contract not found."),
            _ => FleetResult<SupportContract>.Fail(FleetError.Conflict, "The contract was changed by someone else. Reload and try again."),
        };
    }

    /// <summary>Per-vendor view of the assets given: how many are supported, past end-of-sale or past end-of-support, and how many contracts are active or ending within 90 days.</summary>
    public async Task<IReadOnlyList<VendorSummary>> SummaryAsync(IReadOnlyCollection<Asset> assets, FleetScope scope, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var models = await store.ModelsAsync(null, ct);
        var contracts = await ContractsAsync(null, null, scope, ct);
        var names = (await ProfilesAsync(ct)).ToDictionary(p => p.Vendor, p => p.DisplayName);
        var live = assets.Where(a => !AssetLifecycle.IsEnded(a.State) && a.State != AssetState.Decommissioned).ToList();
        return
        [
            .. Vendors.Select(v =>
            {
                var mine = live.Where(a => a.Vendor == v).Select(a => (a.Model, Support: SupportFor(a, models, now))).ToList();
                var cs = contracts.Where(c => c.Vendor == v && c.IsActive(now)).ToList();
                return new VendorSummary(v, names[v], mine.Count, mine.Count(x => x.Support == ModelSupport.Supported), mine.Count(x => x.Support == ModelSupport.EndOfSale), mine.Count(x => x.Support == ModelSupport.EndOfSupport),
                    mine.Count(x => x.Support == ModelSupport.Unknown), cs.Count, cs.Count(c => c.EndUtc < now.AddDays(90)),
                    [.. mine.GroupBy(x => (x.Model, x.Support)).Select(g => new ModelGroup(g.Key.Model, g.Count(), g.Key.Support)).OrderByDescending(g => g.Assets).Take(50)]);
            }),
        ];
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
