using Atm360.AssetManagement;
using Atm360.CertificateManagement;
using Atm360.FirmwareManagement;
using Atm360.Inventory;
using Atm360.Provisioning;

namespace Atm360.Compliance;

public interface IComplianceStore
{
    Task<ComplianceException?> GetExceptionAsync(Guid id, CancellationToken ct);

    /// <summary>Duplicate when the asset already has a pending or approved exception for the control.</summary>
    Task<CaseStoreOutcome> AddExceptionAsync(ComplianceException e, CancellationToken ct);

    Task<CaseStoreOutcome> ReplaceExceptionAsync(ComplianceException e, long expectedRevision, CancellationToken ct);

    Task<IReadOnlyList<ComplianceException>> ExceptionsAsync(ExceptionQuery q, FleetScope scope, int limit, CancellationToken ct);

    /// <summary>Approved exceptions that have not expired, for scoring.</summary>
    Task<IReadOnlyList<ComplianceException>> ActiveExceptionsAsync(DateTimeOffset now, FleetScope scope, CancellationToken ct);

    Task SaveSnapshotAsync(ComplianceSnapshot s, CancellationToken ct);

    Task<IReadOnlyList<ComplianceSnapshot>> SnapshotsAsync(string? bank, int limit, FleetScope scope, CancellationToken ct);
}

public sealed class InMemoryComplianceStore : IComplianceStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, ComplianceException> _exceptions = [];
    private readonly List<ComplianceSnapshot> _snapshots = [];
    private long _seq;

    public Task<ComplianceException?> GetExceptionAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_exceptions.GetValueOrDefault(id));
        }
    }

    public Task<CaseStoreOutcome> AddExceptionAsync(ComplianceException e, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_exceptions.Values.Any(x => x.AssetId == e.AssetId && string.Equals(x.ControlId, e.ControlId, StringComparison.OrdinalIgnoreCase) && x.State is ExceptionState.Pending or ExceptionState.Approved))
            {
                return Task.FromResult(CaseStoreOutcome.Duplicate);
            }

            _exceptions[e.Id] = e with { Seq = ++_seq };
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }

    public Task<CaseStoreOutcome> ReplaceExceptionAsync(ComplianceException e, long expectedRevision, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_exceptions.TryGetValue(e.Id, out var cur))
            {
                return Task.FromResult(CaseStoreOutcome.NotFound);
            }

            if (cur.Revision != expectedRevision)
            {
                return Task.FromResult(CaseStoreOutcome.VersionConflict);
            }

            _exceptions[e.Id] = e with { Seq = cur.Seq };
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }

    public Task<IReadOnlyList<ComplianceException>> ExceptionsAsync(ExceptionQuery q, FleetScope scope, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            IEnumerable<ComplianceException> rows = _exceptions.Values.Where(e => e.Seq > q.AfterSeq && scope.Allows(e.BankCode, e.RegionCode, e.Vendor ?? FleetVendor.Unknown));
            if (q.BankCode is not null)
            {
                rows = rows.Where(e => string.Equals(e.BankCode, q.BankCode, StringComparison.OrdinalIgnoreCase));
            }

            if (q.State is { } s)
            {
                rows = rows.Where(e => e.State == s);
            }

            if (q.AssetId is { } a)
            {
                rows = rows.Where(e => e.AssetId == a);
            }

            IReadOnlyList<ComplianceException> r = [.. rows.OrderBy(e => e.Seq).Take(limit)];
            return Task.FromResult(r);
        }
    }

    public Task<IReadOnlyList<ComplianceException>> ActiveExceptionsAsync(DateTimeOffset now, FleetScope scope, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<ComplianceException> r = [.. _exceptions.Values.Where(e => e.Waives(now) && scope.Allows(e.BankCode, e.RegionCode, e.Vendor ?? FleetVendor.Unknown))];
            return Task.FromResult(r);
        }
    }

    public Task SaveSnapshotAsync(ComplianceSnapshot s, CancellationToken ct)
    {
        lock (_gate)
        {
            _snapshots.Add(s with { Seq = _snapshots.Count + 1 });
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<ComplianceSnapshot>> SnapshotsAsync(string? bank, int limit, FleetScope scope, CancellationToken ct)
    {
        lock (_gate)
        {
            // A snapshot for the whole fleet (no bank) is visible only to a scope that is not limited to some banks.
            IReadOnlyList<ComplianceSnapshot> r = [.. _snapshots
                .Where(s => (bank is null || string.Equals(s.BankCode, bank, StringComparison.OrdinalIgnoreCase)) && (s.BankCode is null ? scope.Banks is null : scope.Banks is null || scope.Banks.Contains(s.BankCode, StringComparer.OrdinalIgnoreCase)))
                .OrderByDescending(s => s.AtUtc).ThenByDescending(s => s.Seq).Take(limit)];
            return Task.FromResult(r);
        }
    }
}

/// <summary>Loads the assets and the facts about them that the controls need. Anything not enabled is simply not assessed.</summary>
public interface IComplianceSource
{
    Task<ComplianceBatch> LoadAsync(FleetScope scope, string? bank, string? region, FleetVendor? vendor, int take, CancellationToken ct);
}

/// <summary>
/// Reads from the other fleet modules: assets, inventory, the firmware catalogue, approved baselines, the certificate register and vendor model dates. Read-only.
/// A module that is not enabled is passed as null and its controls are reported as not assessed.
/// </summary>
public sealed class FleetComplianceSource(AssetService assets, InventoryService? inventory, FirmwareCatalogue? firmware, BaselineService? baselines, CertificateService? certificates, IVendorStore vendors, TimeProvider time) : IComplianceSource
{
    public async Task<ComplianceBatch> LoadAsync(FleetScope scope, string? bank, string? region, FleetVendor? vendor, int take, CancellationToken ct)
    {
        var list = new List<Asset>();
        long after = 0;
        var truncated = false;
        while (true)
        {
            var page = (await assets.ListAsync(new AssetQuery { BankCode = bank, RegionCode = region, Vendor = vendor, AfterSeq = after, PageSize = 500 }, scope, ct)).Value!;
            list.AddRange(page.Items.Where(a => !AssetLifecycle.IsEnded(a.State)));
            if (page.NextAfterSeq is not { } n)
            {
                break;
            }

            if (list.Count >= take)
            {
                truncated = true;
                break;
            }

            after = n;
        }

        truncated |= list.Count > take;
        list = [.. list.Take(take)];
        var now = time.GetUtcNow();
        var assessable = new HashSet<string> { ComplianceEngine.Linked, ComplianceEngine.Warranty, ComplianceEngine.Lease, ComplianceEngine.VendorSupport };
        var models = await vendors.ModelsAsync(null, ct);

        IReadOnlyList<FirmwareImage> images = [];
        IReadOnlyList<ConfigBaseline> approved = [];
        if (inventory is not null)
        {
            assessable.Add(ComplianceEngine.InventoryFresh);
        }

        if (inventory is not null && firmware is not null)
        {
            images = await firmware.ListAsync(null, null, null, ct);
            assessable.Add(ComplianceEngine.FirmwareRevoked);
            assessable.Add(ComplianceEngine.FirmwareCurrent);
        }

        if (inventory is not null && baselines is not null)
        {
            approved = await baselines.ListAsync(ReleaseStatus.Approved, ct);
            assessable.Add(ComplianceEngine.BaselineDrift);
        }

        var certsByTerminal = new Dictionary<string, List<(CertificateRecord, CertificateAssessment)>>(StringComparer.OrdinalIgnoreCase);
        if (certificates is not null)
        {
            assessable.Add(ComplianceEngine.Certificates);
            long cursor = 0;
            while (true)
            {
                var (items, next) = await certificates.ListAsync(new CertificateQuery { State = CertificateState.Active, AfterSeq = cursor, PageSize = 500 }, scope, ct);
                foreach (var c in items.Where(c => c.TerminalId is not null))
                {
                    if (!certsByTerminal.TryGetValue(c.TerminalId!, out var l))
                    {
                        certsByTerminal[c.TerminalId!] = l = [];
                    }

                    l.Add((c, certificates.Assess(c)));
                }

                if (next is not { } n || certsByTerminal.Values.Sum(v => v.Count) >= 50_000)
                {
                    break;
                }

                cursor = n;
            }
        }

        var inputs = new List<ComplianceInput>(list.Count);
        var hardwareByAsset = new Dictionary<Guid, IReadOnlyList<HardwareComponentRecord>>();
        var softwareByAsset = new Dictionary<Guid, IReadOnlyList<SoftwareRecord>>();
        if (inventory is not null)
        {
            foreach (var a in list)
            {
                hardwareByAsset[a.Id] = await inventory.HardwareAsync(a.Id, ct);
                softwareByAsset[a.Id] = await inventory.SoftwareAsync(a.Id, ct);
            }
        }

        IReadOnlyList<FirmwareFinding> firmwareFindings = [];
        if (inventory is not null && firmware is not null)
        {
            firmwareFindings = FirmwareAdvisor.Evaluate(list, hardwareByAsset.Values.SelectMany(h => h), images);
        }

        IReadOnlyList<HardwareComponentRecord> noHardware = [];
        IReadOnlyList<SoftwareRecord> noSoftware = [];
        IReadOnlyList<(CertificateRecord Cert, CertificateAssessment Assessment)> noCerts = [];
        foreach (var a in list)
        {
            var hardware = hardwareByAsset.GetValueOrDefault(a.Id) ?? noHardware;
            var software = softwareByAsset.GetValueOrDefault(a.Id) ?? noSoftware;
            IReadOnlyList<DriftResult> drift = inventory is not null && baselines is not null ? DriftEvaluator.Evaluate(a, hardware, software, approved) : [];
            IReadOnlyList<(CertificateRecord Cert, CertificateAssessment Assessment)> certs = a.TerminalId is not null && certsByTerminal.TryGetValue(a.TerminalId, out var cs) ? [.. cs] : noCerts;
            inputs.Add(new ComplianceInput(a, hardware, software, drift, [.. firmwareFindings.Where(f => f.AssetId == a.Id)], certs, VendorService.SupportFor(a, models, now)));
        }

        return new ComplianceBatch(inputs, truncated, assessable);
    }
}

/// <summary>Compliance reports, exceptions and snapshots. Exceptions need a second person and an end date; a snapshot is a saved result so trends can be shown.</summary>
public sealed class ComplianceService(IComplianceStore store, IComplianceSource source, AssetService assets, ComplianceOptions options, TimeProvider time)
{
    public async Task<ComplianceReport> EvaluateAsync(FleetScope scope, string? bank, string? region, FleetVendor? vendor, int? take, CancellationToken ct)
    {
        var batch = await source.LoadAsync(scope, bank?.ToUpperInvariant(), region, vendor, Math.Clamp(take ?? options.MaxAssets, 1, options.MaxAssets), ct);
        return ComplianceEngine.Evaluate(batch, await store.ActiveExceptionsAsync(time.GetUtcNow(), scope, ct), time.GetUtcNow(), options);
    }

    /// <summary>One asset's findings, with any waived ones marked.</summary>
    public async Task<FleetResult<(IReadOnlyList<Finding> Findings, IReadOnlyList<Finding> Waived)>> AssetAsync(Guid assetId, FleetScope scope, CancellationToken ct)
    {
        var a = await assets.GetAsync(assetId, scope, ct);
        if (!a.Ok)
        {
            return FleetResult<(IReadOnlyList<Finding>, IReadOnlyList<Finding>)>.Fail(FleetError.NotFound, "Asset not found.");
        }

        var batch = await source.LoadAsync(scope, a.Value!.BankCode, a.Value.RegionCode, a.Value.Vendor, options.MaxAssets, ct);
        var input = batch.Inputs.FirstOrDefault(i => i.Asset.Id == assetId);
        var now = time.GetUtcNow();
        IReadOnlyList<Finding> findings = input is null ? [] : ComplianceEngine.Check(input, now, options, batch.Assessable);
        var waivers = (await store.ActiveExceptionsAsync(now, scope, ct)).Where(e => e.AssetId == assetId).Select(e => e.ControlId.ToUpperInvariant()).ToHashSet();
        return FleetResult<(IReadOnlyList<Finding>, IReadOnlyList<Finding>)>.Success(([.. findings.Where(f => !waivers.Contains(f.ControlId))], [.. findings.Where(f => waivers.Contains(f.ControlId))]));
    }

    /// <summary>Saves one snapshot for each bank in the result, from a single evaluation. The caller's scope decides which banks are included.</summary>
    public async Task<IReadOnlyList<ComplianceSnapshot>> TakeSnapshotsAsync(string actor, FleetScope scope, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var batch = await source.LoadAsync(scope, null, null, null, options.MaxAssets, ct);
        var waivers = await store.ActiveExceptionsAsync(now, scope, ct);
        var taken = new List<ComplianceSnapshot>();
        foreach (var group in batch.Inputs.GroupBy(i => i.Asset.BankCode, StringComparer.OrdinalIgnoreCase))
        {
            var report = ComplianceEngine.Evaluate(batch with { Inputs = [.. group] }, waivers, now, options, 0);
            var snap = new ComplianceSnapshot(Guid.NewGuid(), 0, now, group.Key.ToUpperInvariant(), report.AssetsChecked, batch.Truncated, report.Score, actor,
                [.. report.Controls.Select(c => new SnapshotControl(c.Control.Id, c.Passed, c.Failed, c.Waived, c.Assessed))]);
            await store.SaveSnapshotAsync(snap, ct);
            taken.Add(snap);
        }

        return taken;
    }

    public Task<IReadOnlyList<ComplianceSnapshot>> SnapshotsAsync(string? bank, int limit, FleetScope scope, CancellationToken ct) => store.SnapshotsAsync(bank?.ToUpperInvariant(), Math.Clamp(limit, 1, 500), scope, ct);

    // ---- exceptions

    public async Task<FleetResult<ComplianceException>> RequestExceptionAsync(string controlId, Guid assetId, string reason, DateTimeOffset expiresUtc, string actor, FleetScope scope, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            return FleetResult<ComplianceException>.Fail(FleetError.Disabled, "Compliance management is not enabled.");
        }

        var text = AssetValidation.CheckText(actor, "actor", 128, true) ?? AssetValidation.CheckText(reason, "reason", 400, true);
        if (text is not null)
        {
            return FleetResult<ComplianceException>.Fail(FleetError.Invalid, text);
        }

        if (!ComplianceEngine.IsKnown(controlId ?? string.Empty))
        {
            return FleetResult<ComplianceException>.Fail(FleetError.Invalid, "Unknown control.");
        }

        var now = time.GetUtcNow();
        if (expiresUtc <= now || expiresUtc > now.AddDays(options.MaxExceptionDays))
        {
            return FleetResult<ComplianceException>.Fail(FleetError.Invalid, $"An exception must end in the future and within {options.MaxExceptionDays} days.");
        }

        var a = await assets.GetAsync(assetId, scope, ct);
        if (!a.Ok)
        {
            return FleetResult<ComplianceException>.Fail(FleetError.NotFound, "Asset not found.");
        }

        var e = new ComplianceException
        {
            Id = Guid.NewGuid(), ControlId = ComplianceEngine.Find(controlId!).Id, AssetId = assetId, BankCode = a.Value!.BankCode, RegionCode = a.Value.RegionCode, Vendor = a.Value.Vendor, Reason = reason.Trim(),
            ExpiresUtc = expiresUtc, RequestedBy = actor.Trim(), CreatedUtc = now,
        };
        return await store.AddExceptionAsync(e, ct) == CaseStoreOutcome.Ok ? FleetResult<ComplianceException>.Success(e) : FleetResult<ComplianceException>.Fail(FleetError.Duplicate, "This asset already has a pending or approved exception for that control.");
    }

    /// <summary>Approve or reject a pending exception. The decider must not be the requester.</summary>
    public async Task<FleetResult<ComplianceException>> DecideExceptionAsync(Guid id, bool approve, string? note, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        var got = await GetExceptionAsync(id, scope, ct);
        if (!got.Ok)
        {
            return got;
        }

        var e = got.Value!;
        var text = AssetValidation.CheckText(actor, "actor", 128, true) ?? AssetValidation.CheckText(note, "note", 300, !approve);
        if (text is not null)
        {
            return FleetResult<ComplianceException>.Fail(FleetError.Invalid, text);
        }

        if (e.State != ExceptionState.Pending)
        {
            return FleetResult<ComplianceException>.Fail(FleetError.NotAllowed, "Only a pending exception can be decided.");
        }

        if (string.Equals(actor.Trim(), e.RequestedBy, StringComparison.OrdinalIgnoreCase))
        {
            return FleetResult<ComplianceException>.Fail(FleetError.NeedsApproval, "An exception must be decided by someone other than the person who requested it.");
        }

        if (approve && e.ExpiresUtc <= time.GetUtcNow())
        {
            return FleetResult<ComplianceException>.Fail(FleetError.NotAllowed, "The exception has already expired.");
        }

        return await Save(e with { State = approve ? ExceptionState.Approved : ExceptionState.Rejected, DecidedBy = actor.Trim(), DecidedUtc = time.GetUtcNow(), DecisionNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim(), Revision = e.Revision + 1 }, expectedRevision, ct);
    }

    public async Task<FleetResult<ComplianceException>> RevokeExceptionAsync(Guid id, string reason, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        var got = await GetExceptionAsync(id, scope, ct);
        if (!got.Ok)
        {
            return got;
        }

        var text = AssetValidation.CheckText(actor, "actor", 128, true) ?? AssetValidation.CheckText(reason, "reason", 300, true);
        if (text is not null)
        {
            return FleetResult<ComplianceException>.Fail(FleetError.Invalid, text);
        }

        if (got.Value!.State is not (ExceptionState.Pending or ExceptionState.Approved))
        {
            return FleetResult<ComplianceException>.Fail(FleetError.NotAllowed, "This exception is already closed.");
        }

        return await Save(got.Value with { State = ExceptionState.Revoked, DecidedBy = actor.Trim(), DecidedUtc = time.GetUtcNow(), DecisionNote = reason.Trim(), Revision = got.Value.Revision + 1 }, expectedRevision, ct);
    }

    public async Task<FleetResult<ComplianceException>> GetExceptionAsync(Guid id, FleetScope scope, CancellationToken ct)
    {
        var e = await store.GetExceptionAsync(id, ct);
        return e is null || !scope.Allows(e.BankCode, e.RegionCode, e.Vendor ?? FleetVendor.Unknown) ? FleetResult<ComplianceException>.Fail(FleetError.NotFound, "Exception not found.") : FleetResult<ComplianceException>.Success(e);
    }

    public async Task<(IReadOnlyList<ComplianceException> Items, long? Next)> ExceptionsAsync(ExceptionQuery q, FleetScope scope, CancellationToken ct)
    {
        var size = Math.Clamp(q.PageSize, 1, 500);
        var rows = await store.ExceptionsAsync(q, scope, size + 1, ct);
        var items = rows.Take(size).ToList();
        return (items, rows.Count > size ? items[^1].Seq : null);
    }

    private async Task<FleetResult<ComplianceException>> Save(ComplianceException next, long expectedRevision, CancellationToken ct) =>
        await store.ReplaceExceptionAsync(next, expectedRevision, ct) switch
        {
            CaseStoreOutcome.Ok => FleetResult<ComplianceException>.Success(next),
            CaseStoreOutcome.NotFound => FleetResult<ComplianceException>.Fail(FleetError.NotFound, "Exception not found."),
            _ => FleetResult<ComplianceException>.Fail(FleetError.Conflict, "The exception was changed by someone else. Reload and try again."),
        };
}
