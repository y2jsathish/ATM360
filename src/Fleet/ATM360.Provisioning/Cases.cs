using Atm360.AssetManagement;

namespace Atm360.Provisioning;

public enum CaseStoreOutcome
{
    Ok,
    NotFound,
    VersionConflict,
    Duplicate,
}

public interface ICaseStore
{
    Task<WorkflowCase?> GetAsync(Guid id, CancellationToken ct);

    /// <summary>The Open or Approved case for an asset, if any.</summary>
    Task<WorkflowCase?> ActiveForAssetAsync(Guid assetId, CancellationToken ct);

    /// <summary>Duplicate when the asset already has an active case.</summary>
    Task<CaseStoreOutcome> AddAsync(WorkflowCase c, CaseEvent first, CancellationToken ct);

    /// <summary>Writes the case (state, approvals, steps) and its history row together, only if the revision still matches.</summary>
    Task<CaseStoreOutcome> ReplaceAsync(WorkflowCase c, long expectedRevision, CaseEvent ev, CancellationToken ct);

    Task<IReadOnlyList<WorkflowCase>> QueryAsync(CaseQuery q, FleetScope scope, int limit, CancellationToken ct);

    Task<IReadOnlyList<CaseEvent>> EventsAsync(Guid caseId, CancellationToken ct);
}

public sealed class InMemoryCaseStore : ICaseStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, WorkflowCase> _cases = [];
    private readonly List<CaseEvent> _events = [];
    private long _seq;

    public Task<WorkflowCase?> GetAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_cases.GetValueOrDefault(id));
        }
    }

    public Task<WorkflowCase?> ActiveForAssetAsync(Guid assetId, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_cases.Values.FirstOrDefault(c => c.AssetId == assetId && c.IsActive));
        }
    }

    public Task<CaseStoreOutcome> AddAsync(WorkflowCase c, CaseEvent first, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_cases.Values.Any(x => x.AssetId == c.AssetId && x.IsActive))
            {
                return Task.FromResult(CaseStoreOutcome.Duplicate);
            }

            _cases[c.Id] = c with { Seq = ++_seq };
            _events.Add(first);
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }

    public Task<CaseStoreOutcome> ReplaceAsync(WorkflowCase c, long expectedRevision, CaseEvent ev, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_cases.TryGetValue(c.Id, out var cur))
            {
                return Task.FromResult(CaseStoreOutcome.NotFound);
            }

            if (cur.Revision != expectedRevision)
            {
                return Task.FromResult(CaseStoreOutcome.VersionConflict);
            }

            _cases[c.Id] = c with { Seq = cur.Seq };
            _events.Add(ev);
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }

    public Task<IReadOnlyList<WorkflowCase>> QueryAsync(CaseQuery q, FleetScope scope, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            IEnumerable<WorkflowCase> rows = _cases.Values.Where(c => c.Seq > q.AfterSeq && scope.Allows(c.BankCode, c.RegionCode, c.Vendor ?? FleetVendor.Unknown));
            if (q.BankCode is not null)
            {
                rows = rows.Where(c => string.Equals(c.BankCode, q.BankCode, StringComparison.OrdinalIgnoreCase));
            }

            if (q.RegionCode is not null)
            {
                rows = rows.Where(c => string.Equals(c.RegionCode, q.RegionCode, StringComparison.OrdinalIgnoreCase));
            }

            if (q.Kind is { } k)
            {
                rows = rows.Where(c => c.Kind == k);
            }

            if (q.State is { } s)
            {
                rows = rows.Where(c => c.State == s);
            }

            if (q.AssetId is { } a)
            {
                rows = rows.Where(c => c.AssetId == a);
            }

            IReadOnlyList<WorkflowCase> r = [.. rows.OrderBy(c => c.Seq).Take(limit)];
            return Task.FromResult(r);
        }
    }

    public Task<IReadOnlyList<CaseEvent>> EventsAsync(Guid caseId, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<CaseEvent> r = [.. _events.Where(e => e.CaseId == caseId).OrderBy(e => e.AtUtc)];
            return Task.FromResult(r);
        }
    }
}

/// <summary>
/// Provisioning and decommissioning cases. A case moves the asset along the lifecycle through <see cref="AssetService"/>, so every rule there (scope, versions, history, dual control)
/// still applies. Approvals are by an authenticated person who is not the one who opened the case. Nothing here contacts a terminal; the checklist steps are confirmations by people.
/// </summary>
public sealed class CaseService(ICaseStore store, AssetService assets, ProvisioningOptions options, TimeProvider time)
{
    public async Task<FleetResult<WorkflowCase>> OpenAsync(CaseKind kind, Guid assetId, string reason, string actor, FleetScope scope, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.Disabled, "Provisioning and decommissioning are not enabled.");
        }

        var text = AssetValidation.CheckText(actor, "actor", 128, true) ?? AssetValidation.CheckText(reason, "reason", 300, true);
        if (text is not null || !Enum.IsDefined(kind))
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.Invalid, text ?? "Unknown kind.");
        }

        var a = await assets.GetAsync(assetId, scope, ct);
        if (!a.Ok)
        {
            return FleetResult<WorkflowCase>.Fail(a.Error, a.Message ?? string.Empty);
        }

        var asset = a.Value!;
        if (await store.ActiveForAssetAsync(assetId, ct) is not null)
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.Duplicate, "This asset already has an open case.");
        }

        var target = kind == CaseKind.Provisioning ? AssetState.Provisioning : AssetState.Decommissioning;
        if (!AssetLifecycle.CanMove(asset.State, target))
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.NotAllowed, $"A {asset.State} asset cannot start {kind.ToString().ToLowerInvariant()}.");
        }

        var now = time.GetUtcNow();
        var c = new WorkflowCase
        {
            Id = Guid.NewGuid(), Kind = kind, AssetId = assetId, BankCode = asset.BankCode, RegionCode = asset.RegionCode, Vendor = asset.Vendor, TerminalId = asset.TerminalId, Reason = reason.Trim(),
            OpenedBy = actor.Trim(), OpenedUtc = now, Steps = [.. WorkflowTemplates.For(kind)],
        };
        if (await store.AddAsync(c, new CaseEvent(c.Id, now, c.OpenedBy, "Opened", c.Reason), ct) != CaseStoreOutcome.Ok)
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.Duplicate, "This asset already has an open case.");
        }

        if (kind == CaseKind.Provisioning)
        {
            // Provisioning starts the asset moving straight away. Decommissioning waits for a second person (see ApproveAsync).
            var moved = await MoveAssetAsync(c, AssetState.Provisioning, c.OpenedBy, null, scope, ct);
            if (!moved.Ok)
            {
                await store.ReplaceAsync(c with { State = CaseState.Cancelled, CancelReason = "The asset could not be moved: " + moved.Message, Revision = c.Revision + 1 }, c.Revision,
                    new CaseEvent(c.Id, now, c.OpenedBy, "Cancelled", moved.Message), ct);
                return FleetResult<WorkflowCase>.Fail(moved.Error, moved.Message ?? string.Empty);
            }
        }

        return FleetResult<WorkflowCase>.Success(c);
    }

    public async Task<FleetResult<WorkflowCase>> GetAsync(Guid id, FleetScope scope, CancellationToken ct)
    {
        var c = await store.GetAsync(id, ct);
        return c is null || !scope.Allows(c.BankCode, c.RegionCode, c.Vendor ?? FleetVendor.Unknown) ? NotFound() : FleetResult<WorkflowCase>.Success(c);
    }

    public async Task<(IReadOnlyList<WorkflowCase> Items, long? Next)> ListAsync(CaseQuery q, FleetScope scope, CancellationToken ct)
    {
        var size = Math.Clamp(q.PageSize, 1, 500);
        var rows = await store.QueryAsync(q, scope, size + 1, ct);
        var items = rows.Take(size).ToList();
        return (items, rows.Count > size ? items[^1].Seq : null);
    }

    public async Task<FleetResult<IReadOnlyList<CaseEvent>>> EventsAsync(Guid id, FleetScope scope, CancellationToken ct)
    {
        var c = await GetAsync(id, scope, ct);
        return c.Ok ? FleetResult<IReadOnlyList<CaseEvent>>.Success(await store.EventsAsync(id, ct)) : FleetResult<IReadOnlyList<CaseEvent>>.Fail(c.Error, c.Message ?? string.Empty);
    }

    /// <summary>A person confirms one checklist step. The terminal-link step is checked against the asset record rather than taken on trust.</summary>
    public async Task<FleetResult<WorkflowCase>> CompleteStepAsync(Guid id, string key, string? note, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        var got = await GetAsync(id, scope, ct);
        if (!got.Ok)
        {
            return got;
        }

        var c = got.Value!;
        var text = AssetValidation.CheckText(actor, "actor", 128, true) ?? AssetValidation.CheckText(note, "note", 300, false);
        if (text is not null)
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.Invalid, text);
        }

        // A decommissioning checklist is worked after approval; a provisioning checklist while the case is open.
        var workable = c.Kind == CaseKind.Provisioning ? c.State == CaseState.Open : c.State == CaseState.Approved;
        if (!workable)
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.NotAllowed, c.Kind == CaseKind.Decommissioning && c.State == CaseState.Open ? "The request must be approved before the checklist is worked." : "The case is closed.");
        }

        var step = c.Steps.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.Ordinal));
        if (step is null)
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.Invalid, "Unknown step.");
        }

        if (step.IsDone)
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.Duplicate, "The step is already done.");
        }

        if (key == WorkflowTemplates.TerminalLinked)
        {
            var a = await assets.GetAsync(c.AssetId, scope, ct);
            if (!a.Ok || string.IsNullOrWhiteSpace(a.Value!.TerminalId))
            {
                return FleetResult<WorkflowCase>.Fail(FleetError.NotAllowed, "The asset has no terminal id yet. Link it first.");
            }
        }

        var now = time.GetUtcNow();
        var next = c with { Steps = [.. c.Steps.Select(s => s == step ? s with { DoneBy = actor.Trim(), DoneUtc = now, Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim() } : s)], Revision = c.Revision + 1 };
        return await Save(next, expectedRevision, new CaseEvent(c.Id, now, actor.Trim(), "StepDone", key), ct);
    }

    /// <summary>Decommissioning only. A second person approves the request; the asset then moves to Decommissioning with both names in its history.</summary>
    public async Task<FleetResult<WorkflowCase>> ApproveAsync(Guid id, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        var got = await GetAsync(id, scope, ct);
        if (!got.Ok)
        {
            return got;
        }

        var c = got.Value!;
        var text = AssetValidation.CheckText(actor, "actor", 128, true);
        if (text is not null)
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.Invalid, text);
        }

        if (c.Kind != CaseKind.Decommissioning || c.State != CaseState.Open)
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.NotAllowed, "Only an open decommissioning request can be approved.");
        }

        if (Same(actor, c.OpenedBy))
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.NeedsApproval, "A decommissioning request must be approved by someone other than the person who opened it.");
        }

        var moved = await MoveAssetAsync(c, AssetState.Decommissioning, c.OpenedBy, actor.Trim(), scope, ct);
        if (!moved.Ok)
        {
            return FleetResult<WorkflowCase>.Fail(moved.Error, moved.Message ?? string.Empty);
        }

        var now = time.GetUtcNow();
        return await Save(c with { State = CaseState.Approved, ApprovedBy = actor.Trim(), ApprovedUtc = now, Revision = c.Revision + 1 }, expectedRevision, new CaseEvent(c.Id, now, actor.Trim(), "Approved", null), ct);
    }

    /// <summary>
    /// Finishes a case once every step is confirmed. Provisioning: the asset becomes Active (the asset rules still need its terminal id). Decommissioning: the asset becomes Decommissioned,
    /// and the person completing must not be the one who opened the case.
    /// </summary>
    public async Task<FleetResult<WorkflowCase>> CompleteAsync(Guid id, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        var got = await GetAsync(id, scope, ct);
        if (!got.Ok)
        {
            return got;
        }

        var c = got.Value!;
        var text = AssetValidation.CheckText(actor, "actor", 128, true);
        if (text is not null)
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.Invalid, text);
        }

        var ready = c.Kind == CaseKind.Provisioning ? c.State == CaseState.Open : c.State == CaseState.Approved;
        if (!ready)
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.NotAllowed, "The case is not ready to complete.");
        }

        if (!c.AllStepsDone)
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.NotAllowed, "Every checklist step must be done first.");
        }

        if (Same(actor, c.OpenedBy))
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.NeedsApproval, "A case must be completed by someone other than the person who opened it.");
        }

        var to = c.Kind == CaseKind.Provisioning ? AssetState.Active : AssetState.Decommissioned;
        var moved = await MoveAssetAsync(c, to, c.OpenedBy, actor.Trim(), scope, ct);
        if (!moved.Ok)
        {
            return FleetResult<WorkflowCase>.Fail(moved.Error, moved.Message ?? string.Empty);
        }

        var now = time.GetUtcNow();
        return await Save(c with { State = CaseState.Completed, CompletedBy = actor.Trim(), CompletedUtc = now, Revision = c.Revision + 1 }, expectedRevision, new CaseEvent(c.Id, now, actor.Trim(), "Completed", null), ct);
    }

    /// <summary>
    /// Cancels a case. A provisioning case puts the asset back in stock. A decommissioning request can only be cancelled before it is approved,
    /// because the lifecycle has no way back from Decommissioning.
    /// </summary>
    public async Task<FleetResult<WorkflowCase>> CancelAsync(Guid id, string reason, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        var got = await GetAsync(id, scope, ct);
        if (!got.Ok)
        {
            return got;
        }

        var c = got.Value!;
        var text = AssetValidation.CheckText(actor, "actor", 128, true) ?? AssetValidation.CheckText(reason, "reason", 300, true);
        if (text is not null)
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.Invalid, text);
        }

        if (!c.IsActive || (c.Kind == CaseKind.Decommissioning && c.State == CaseState.Approved))
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.NotAllowed, "This case can no longer be cancelled.");
        }

        if (c.Kind == CaseKind.Provisioning)
        {
            var moved = await MoveAssetAsync(c, AssetState.InStock, actor.Trim(), null, scope, ct);
            if (!moved.Ok)
            {
                return FleetResult<WorkflowCase>.Fail(moved.Error, moved.Message ?? string.Empty);
            }
        }

        var now = time.GetUtcNow();
        return await Save(c with { State = CaseState.Cancelled, CancelReason = reason.Trim(), Revision = c.Revision + 1 }, expectedRevision, new CaseEvent(c.Id, now, actor.Trim(), "Cancelled", reason.Trim()), ct);
    }

    /// <summary>After a decommissioning case is complete, a second person confirms disposal. The asset becomes Disposed, its serial number and tag may then be registered again, and it cannot be edited.</summary>
    public async Task<FleetResult<WorkflowCase>> DisposeAsync(Guid id, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        var got = await GetAsync(id, scope, ct);
        if (!got.Ok)
        {
            return got;
        }

        var c = got.Value!;
        var text = AssetValidation.CheckText(actor, "actor", 128, true);
        if (text is not null)
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.Invalid, text);
        }

        if (c.Kind != CaseKind.Decommissioning || c.State != CaseState.Completed || c.DisposedBy is not null)
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.NotAllowed, "Only a completed decommissioning case that has not been disposed can be disposed.");
        }

        if (Same(actor, c.OpenedBy))
        {
            return FleetResult<WorkflowCase>.Fail(FleetError.NeedsApproval, "Disposal must be confirmed by someone other than the person who opened the case.");
        }

        var moved = await MoveAssetAsync(c, AssetState.Disposed, c.OpenedBy, actor.Trim(), scope, ct);
        if (!moved.Ok)
        {
            return FleetResult<WorkflowCase>.Fail(moved.Error, moved.Message ?? string.Empty);
        }

        var now = time.GetUtcNow();
        return await Save(c with { DisposedBy = actor.Trim(), DisposedUtc = now, Revision = c.Revision + 1 }, expectedRevision, new CaseEvent(c.Id, now, actor.Trim(), "Disposed", null), ct);
    }

    /// <summary>
    /// Moves the asset, or accepts that it is already there (a retry after the case write failed). The asset write and the case write are two stores, so this makes each step safe to repeat.
    /// </summary>
    private async Task<FleetResult<Asset>> MoveAssetAsync(WorkflowCase c, AssetState to, string requestedBy, string? approvedBy, FleetScope scope, CancellationToken ct)
    {
        var a = await assets.GetAsync(c.AssetId, scope, ct);
        if (!a.Ok)
        {
            return a;
        }

        if (a.Value!.State == to)
        {
            return a;
        }

        return await assets.ChangeStateAsync(c.AssetId, to, a.Value.Version, requestedBy, approvedBy, $"{c.Kind} case: {c.Reason}", c.Id.ToString(), scope, ct);
    }

    private async Task<FleetResult<WorkflowCase>> Save(WorkflowCase next, long expectedRevision, CaseEvent ev, CancellationToken ct) =>
        await store.ReplaceAsync(next, expectedRevision, ev, ct) switch
        {
            CaseStoreOutcome.Ok => FleetResult<WorkflowCase>.Success(next),
            CaseStoreOutcome.NotFound => NotFound(),
            _ => FleetResult<WorkflowCase>.Fail(FleetError.Conflict, "The case was changed by someone else. Reload and try again."),
        };

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static FleetResult<WorkflowCase> NotFound() => FleetResult<WorkflowCase>.Fail(FleetError.NotFound, "Case not found.");
}
