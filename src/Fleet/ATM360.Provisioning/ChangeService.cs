using Atm360.AssetManagement;

namespace Atm360.Provisioning;

public interface IChangeStore
{
    Task<ChangeRequest?> GetAsync(Guid id, CancellationToken ct);

    Task<CaseStoreOutcome> AddAsync(ChangeRequest c, RecordEvent first, CancellationToken ct);

    Task<CaseStoreOutcome> ReplaceAsync(ChangeRequest c, long expectedRevision, RecordEvent ev, CancellationToken ct);

    Task<IReadOnlyList<ChangeRequest>> QueryAsync(ChangeQuery q, FleetScope scope, int limit, CancellationToken ct);

    Task<IReadOnlyList<RecordEvent>> EventsAsync(Guid id, CancellationToken ct);

    Task<FreezeWindow?> GetFreezeAsync(Guid id, CancellationToken ct);

    Task<CaseStoreOutcome> AddFreezeAsync(FreezeWindow w, RecordEvent first, CancellationToken ct);

    Task<CaseStoreOutcome> ReplaceFreezeAsync(FreezeWindow w, long expectedRevision, RecordEvent ev, CancellationToken ct);

    /// <summary>Freeze windows that are not cancelled and end after <paramref name="from"/> (newest data first is not needed; the list is small).</summary>
    Task<IReadOnlyList<FreezeWindow>> FreezesAsync(DateTimeOffset from, int limit, CancellationToken ct);
}

public sealed class InMemoryChangeStore : IChangeStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, ChangeRequest> _changes = [];
    private readonly Dictionary<Guid, FreezeWindow> _freezes = [];
    private readonly List<RecordEvent> _events = [];
    private long _seq;
    private long _freezeSeq;

    public Task<ChangeRequest?> GetAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_changes.GetValueOrDefault(id));
        }
    }

    public Task<CaseStoreOutcome> AddAsync(ChangeRequest c, RecordEvent first, CancellationToken ct)
    {
        lock (_gate)
        {
            _changes[c.Id] = c with { Seq = ++_seq };
            _events.Add(first);
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }

    public Task<CaseStoreOutcome> ReplaceAsync(ChangeRequest c, long expectedRevision, RecordEvent ev, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_changes.TryGetValue(c.Id, out var cur))
            {
                return Task.FromResult(CaseStoreOutcome.NotFound);
            }

            if (cur.Revision != expectedRevision)
            {
                return Task.FromResult(CaseStoreOutcome.VersionConflict);
            }

            _changes[c.Id] = c with { Seq = cur.Seq };
            _events.Add(ev);
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }

    public Task<IReadOnlyList<ChangeRequest>> QueryAsync(ChangeQuery q, FleetScope scope, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            IEnumerable<ChangeRequest> rows = _changes.Values.Where(c => c.Seq > q.AfterSeq && ScopeRules.Allows(scope, c.BankCode, c.RegionCode, c.Vendor));
            if (q.BankCode is not null)
            {
                rows = rows.Where(c => string.Equals(c.BankCode, q.BankCode, StringComparison.OrdinalIgnoreCase));
            }

            if (q.RegionCode is not null)
            {
                rows = rows.Where(c => string.Equals(c.RegionCode, q.RegionCode, StringComparison.OrdinalIgnoreCase));
            }

            if (q.State is { } s)
            {
                rows = rows.Where(c => c.State == s);
            }

            if (q.Type is { } t)
            {
                rows = rows.Where(c => c.Type == t);
            }

            IReadOnlyList<ChangeRequest> r = [.. rows.OrderBy(c => c.Seq).Take(limit)];
            return Task.FromResult(r);
        }
    }

    public Task<IReadOnlyList<RecordEvent>> EventsAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<RecordEvent> r = [.. _events.Where(e => e.RecordId == id).OrderBy(e => e.AtUtc)];
            return Task.FromResult(r);
        }
    }

    public Task<FreezeWindow?> GetFreezeAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_freezes.GetValueOrDefault(id));
        }
    }

    public Task<CaseStoreOutcome> AddFreezeAsync(FreezeWindow w, RecordEvent first, CancellationToken ct)
    {
        lock (_gate)
        {
            _freezes[w.Id] = w with { Seq = ++_freezeSeq };
            _events.Add(first);
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }

    public Task<CaseStoreOutcome> ReplaceFreezeAsync(FreezeWindow w, long expectedRevision, RecordEvent ev, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_freezes.TryGetValue(w.Id, out var cur))
            {
                return Task.FromResult(CaseStoreOutcome.NotFound);
            }

            if (cur.Revision != expectedRevision)
            {
                return Task.FromResult(CaseStoreOutcome.VersionConflict);
            }

            _freezes[w.Id] = w with { Seq = cur.Seq };
            _events.Add(ev);
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }

    public Task<IReadOnlyList<FreezeWindow>> FreezesAsync(DateTimeOffset from, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<FreezeWindow> r = [.. _freezes.Values.Where(w => !w.IsCancelled && w.EndUtc > from).OrderBy(w => w.StartUtc).Take(limit)];
            return Task.FromResult(r);
        }
    }
}

/// <summary>
/// Change requests and freeze windows. Approval is by an authenticated person who is not the requester. A normal or standard change cannot be approved inside a freeze window;
/// an emergency change can, with a note, and is flagged. The platform records the decision and the outcome. It does not carry out the change.
/// </summary>
public sealed class ChangeService(IChangeStore store, ProvisioningOptions options, TimeProvider time)
{
    public async Task<FleetResult<ChangeRequest>> CreateAsync(NewChange n, string actor, FleetScope scope, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            return FleetResult<ChangeRequest>.Fail(FleetError.Disabled, "Change and release management are not enabled.");
        }

        var errors = new List<string?>
        {
            AssetValidation.CheckText(actor, "actor", 128, true),
            AssetValidation.CheckText(n.Title, "Title", 120, true),
            AssetValidation.CheckText(n.Description, "Description", 1000, false),
            AssetValidation.CheckText(n.BankCode, "BankCode", 20, true),
            AssetValidation.CheckText(n.RegionCode, "RegionCode", 50, false),
        }.OfType<string>().ToList();
        if (!Enum.IsDefined(n.Type) || !Enum.IsDefined(n.Risk))
        {
            errors.Add("Type or Risk is not recognised.");
        }

        if (n.Vendor is { } v && !Enum.IsDefined(v))
        {
            errors.Add("Vendor is not recognised.");
        }

        if (n.PlannedEndUtc <= n.PlannedStartUtc || n.PlannedEndUtc - n.PlannedStartUtc > TimeSpan.FromDays(31))
        {
            errors.Add("The planned window must end after it starts and last at most 31 days.");
        }

        if (errors.Count > 0)
        {
            return FleetResult<ChangeRequest>.Fail(FleetError.Invalid, string.Join(" ", errors));
        }

        var bank = n.BankCode.Trim().ToUpperInvariant();
        var region = string.IsNullOrWhiteSpace(n.RegionCode) ? null : n.RegionCode.Trim();
        if (!ScopeRules.Allows(scope, bank, region, n.Vendor))
        {
            return FleetResult<ChangeRequest>.Fail(FleetError.NotAllowed, "The bank, region or vendor is outside your scope. A change with no region or vendor needs a scope without those limits.");
        }

        var now = time.GetUtcNow();
        var c = new ChangeRequest
        {
            Id = Guid.NewGuid(), Title = n.Title.Trim(), Description = string.IsNullOrWhiteSpace(n.Description) ? null : n.Description.Trim(), Type = n.Type, Risk = n.Risk, BankCode = bank, RegionCode = region,
            Vendor = n.Vendor, PlannedStartUtc = n.PlannedStartUtc, PlannedEndUtc = n.PlannedEndUtc, RequestedBy = actor.Trim(), CreatedUtc = now,
        };
        await store.AddAsync(c, new RecordEvent(c.Id, now, c.RequestedBy, "Created", null), ct);
        return FleetResult<ChangeRequest>.Success(await store.GetAsync(c.Id, ct) ?? c);
    }

    public async Task<FleetResult<ChangeRequest>> GetAsync(Guid id, FleetScope scope, CancellationToken ct)
    {
        var c = await store.GetAsync(id, ct);
        return c is null || !ScopeRules.Allows(scope, c.BankCode, c.RegionCode, c.Vendor) ? NotFound() : FleetResult<ChangeRequest>.Success(c);
    }

    public async Task<(IReadOnlyList<ChangeRequest> Items, long? Next)> ListAsync(ChangeQuery q, FleetScope scope, CancellationToken ct)
    {
        var size = Math.Clamp(q.PageSize, 1, 500);
        var rows = await store.QueryAsync(q, scope, size + 1, ct);
        var items = rows.Take(size).ToList();
        return (items, rows.Count > size ? items[^1].Seq : null);
    }

    public async Task<FleetResult<IReadOnlyList<RecordEvent>>> EventsAsync(Guid id, FleetScope scope, CancellationToken ct)
    {
        var c = await GetAsync(id, scope, ct);
        return c.Ok ? FleetResult<IReadOnlyList<RecordEvent>>.Success(await store.EventsAsync(id, ct)) : FleetResult<IReadOnlyList<RecordEvent>>.Fail(c.Error, c.Message ?? string.Empty);
    }

    public Task<FleetResult<ChangeRequest>> SubmitAsync(Guid id, long expectedRevision, string actor, FleetScope scope, CancellationToken ct) =>
        Transition(id, expectedRevision, actor, scope, ct, ChangeState.Draft, (c, now) => c with { State = ChangeState.Submitted, SubmittedUtc = now }, "Submitted", null);

    /// <summary>Approve or reject a submitted change. The decider must not be the requester.</summary>
    public async Task<FleetResult<ChangeRequest>> DecideAsync(Guid id, bool approve, string? note, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        var got = await GetAsync(id, scope, ct);
        if (!got.Ok)
        {
            return got;
        }

        var c = got.Value!;
        var text = AssetValidation.CheckText(actor, "actor", 128, true) ?? AssetValidation.CheckText(note, "note", 300, !approve || c.Type == ChangeType.Emergency);
        if (text is not null)
        {
            return FleetResult<ChangeRequest>.Fail(FleetError.Invalid, approve && c.Type == ChangeType.Emergency ? "An emergency change needs a note explaining the decision." : text);
        }

        if (c.State != ChangeState.Submitted)
        {
            return FleetResult<ChangeRequest>.Fail(FleetError.NotAllowed, "Only a submitted change can be decided.");
        }

        if (string.Equals(actor.Trim(), c.RequestedBy, StringComparison.OrdinalIgnoreCase))
        {
            return FleetResult<ChangeRequest>.Fail(FleetError.NeedsApproval, "A change must be decided by someone other than the person who requested it.");
        }

        var overrides = false;
        if (approve)
        {
            var freeze = await FreezeFor(c.BankCode, c.RegionCode, c.PlannedStartUtc, c.PlannedEndUtc, ct);
            if (freeze is not null)
            {
                if (c.Type != ChangeType.Emergency)
                {
                    return FleetResult<ChangeRequest>.Fail(FleetError.NotAllowed, $"The planned window falls inside the freeze \"{freeze.Name}\". Only an emergency change can be approved there.");
                }

                overrides = true;
            }
        }

        var now = time.GetUtcNow();
        var next = c with { State = approve ? ChangeState.Approved : ChangeState.Rejected, DecidedBy = actor.Trim(), DecidedUtc = now, DecisionNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim(), OverridesFreeze = overrides, Revision = c.Revision + 1 };
        return await Save(next, expectedRevision, new RecordEvent(c.Id, now, actor.Trim(), approve ? "Approved" : "Rejected", next.DecisionNote), ct);
    }

    /// <summary>Records the outcome of an approved change: implemented or failed.</summary>
    public Task<FleetResult<ChangeRequest>> CloseAsync(Guid id, bool success, string note, long expectedRevision, string actor, FleetScope scope, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(note)
            ? Task.FromResult(FleetResult<ChangeRequest>.Fail(FleetError.Invalid, "A closing note is needed."))
            : Transition(id, expectedRevision, actor, scope, ct, ChangeState.Approved, (c, now) => c with { State = success ? ChangeState.Implemented : ChangeState.Failed, ClosedBy = actor.Trim(), ClosedUtc = now, CloseNote = note.Trim() }, success ? "Implemented" : "Failed", note.Trim());

    public async Task<FleetResult<ChangeRequest>> CancelAsync(Guid id, string reason, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        var got = await GetAsync(id, scope, ct);
        if (!got.Ok)
        {
            return got;
        }

        if (got.Value!.State is not (ChangeState.Draft or ChangeState.Submitted or ChangeState.Approved))
        {
            return FleetResult<ChangeRequest>.Fail(FleetError.NotAllowed, "This change can no longer be cancelled.");
        }

        var text = AssetValidation.CheckText(reason, "reason", 300, true);
        if (text is not null)
        {
            return FleetResult<ChangeRequest>.Fail(FleetError.Invalid, text);
        }

        return await Transition(id, expectedRevision, actor, scope, ct, got.Value.State, (c, now) => c with { State = ChangeState.Cancelled, ClosedBy = actor.Trim(), ClosedUtc = now, CloseNote = reason.Trim() }, "Cancelled", reason.Trim());
    }

    // ---- freeze windows

    public async Task<FleetResult<FreezeWindow>> CreateFreezeAsync(string name, string? bank, string? region, DateTimeOffset start, DateTimeOffset end, string reason, string actor, FleetScope scope, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            return FleetResult<FreezeWindow>.Fail(FleetError.Disabled, "Change and release management are not enabled.");
        }

        var text = AssetValidation.CheckText(actor, "actor", 128, true) ?? AssetValidation.CheckText(name, "Name", 100, true) ?? AssetValidation.CheckText(reason, "Reason", 300, true)
            ?? AssetValidation.CheckText(bank, "BankCode", 20, false) ?? AssetValidation.CheckText(region, "RegionCode", 50, false);
        if (text is not null)
        {
            return FleetResult<FreezeWindow>.Fail(FleetError.Invalid, text);
        }

        if (end <= start || end - start > TimeSpan.FromDays(60))
        {
            return FleetResult<FreezeWindow>.Fail(FleetError.Invalid, "A freeze must end after it starts and last at most 60 days.");
        }

        var b = string.IsNullOrWhiteSpace(bank) ? null : bank.Trim().ToUpperInvariant();
        var r = string.IsNullOrWhiteSpace(region) ? null : region.Trim();
        if (b is null && r is not null)
        {
            return FleetResult<FreezeWindow>.Fail(FleetError.Invalid, "A region needs a bank.");
        }

        if (!FreezeInScope(scope, b, r))
        {
            return FleetResult<FreezeWindow>.Fail(FleetError.NotAllowed, "The freeze covers more than your scope.");
        }

        var now = time.GetUtcNow();
        var w = new FreezeWindow { Id = Guid.NewGuid(), Name = name.Trim(), BankCode = b, RegionCode = r, StartUtc = start, EndUtc = end, Reason = reason.Trim(), CreatedBy = actor.Trim(), CreatedUtc = now };
        await store.AddFreezeAsync(w, new RecordEvent(w.Id, now, w.CreatedBy, "FreezeCreated", w.Name), ct);
        return FleetResult<FreezeWindow>.Success(w);
    }

    public async Task<FleetResult<FreezeWindow>> CancelFreezeAsync(Guid id, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        var w = await store.GetFreezeAsync(id, ct);
        if (w is null || !FreezeInScope(scope, w.BankCode, w.RegionCode))
        {
            return FleetResult<FreezeWindow>.Fail(FleetError.NotFound, "Freeze window not found.");
        }

        if (AssetValidation.CheckText(actor, "actor", 128, true) is { } e)
        {
            return FleetResult<FreezeWindow>.Fail(FleetError.Invalid, e);
        }

        if (w.IsCancelled)
        {
            return FleetResult<FreezeWindow>.Fail(FleetError.NotAllowed, "Already cancelled.");
        }

        var now = time.GetUtcNow();
        var next = w with { CancelledBy = actor.Trim(), CancelledUtc = now, Revision = w.Revision + 1 };
        return await store.ReplaceFreezeAsync(next, expectedRevision, new RecordEvent(w.Id, now, actor.Trim(), "FreezeCancelled", null), ct) switch
        {
            CaseStoreOutcome.Ok => FleetResult<FreezeWindow>.Success(next),
            CaseStoreOutcome.NotFound => FleetResult<FreezeWindow>.Fail(FleetError.NotFound, "Freeze window not found."),
            _ => FleetResult<FreezeWindow>.Fail(FleetError.Conflict, "The freeze window was changed by someone else. Reload and try again."),
        };
    }

    /// <summary>Upcoming and current freeze windows that touch the caller's banks.</summary>
    public async Task<IReadOnlyList<FreezeWindow>> FreezesAsync(FleetScope scope, CancellationToken ct) =>
        [.. (await store.FreezesAsync(time.GetUtcNow().AddDays(-1), 500, ct)).Where(w => w.BankCode is null || scope.Banks is null || scope.Banks.Contains(w.BankCode, StringComparer.OrdinalIgnoreCase))];

    /// <summary>The first freeze window that applies to the bank and region and overlaps the period, if any.</summary>
    public async Task<FreezeWindow?> FreezeFor(string bank, string? region, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        (await store.FreezesAsync(start, 500, ct)).FirstOrDefault(w => w.Covers(bank, region) && w.Overlaps(start, end));

    /// <summary>A freeze may be made or cancelled only by someone whose scope covers everything it freezes (no bank means every bank, no region means the whole bank).</summary>
    private static bool FreezeInScope(FleetScope scope, string? bank, string? region) =>
        (bank is null ? scope.Banks is null : scope.Banks is null || scope.Banks.Contains(bank, StringComparer.OrdinalIgnoreCase))
        && (region is null ? scope.Regions is null : scope.Regions is null || scope.Regions.Contains(region, StringComparer.OrdinalIgnoreCase));

    private async Task<FleetResult<ChangeRequest>> Transition(Guid id, long expectedRevision, string actor, FleetScope scope, CancellationToken ct, ChangeState from, Func<ChangeRequest, DateTimeOffset, ChangeRequest> apply, string action, string? detail)
    {
        var got = await GetAsync(id, scope, ct);
        if (!got.Ok)
        {
            return got;
        }

        var c = got.Value!;
        if (AssetValidation.CheckText(actor, "actor", 128, true) is { } e)
        {
            return FleetResult<ChangeRequest>.Fail(FleetError.Invalid, e);
        }

        if (c.State != from)
        {
            return FleetResult<ChangeRequest>.Fail(FleetError.NotAllowed, $"The change is {c.State}, not {from}.");
        }

        var now = time.GetUtcNow();
        var next = apply(c, now) with { Revision = c.Revision + 1 };
        return await Save(next, expectedRevision, new RecordEvent(c.Id, now, actor.Trim(), action, detail), ct);
    }

    private async Task<FleetResult<ChangeRequest>> Save(ChangeRequest next, long expectedRevision, RecordEvent ev, CancellationToken ct) =>
        await store.ReplaceAsync(next, expectedRevision, ev, ct) switch
        {
            CaseStoreOutcome.Ok => FleetResult<ChangeRequest>.Success(next),
            CaseStoreOutcome.NotFound => NotFound(),
            _ => FleetResult<ChangeRequest>.Fail(FleetError.Conflict, "The change was changed by someone else. Reload and try again."),
        };

    private static FleetResult<ChangeRequest> NotFound() => FleetResult<ChangeRequest>.Fail(FleetError.NotFound, "Change not found.");
}
