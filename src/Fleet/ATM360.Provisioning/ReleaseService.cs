using Atm360.AssetManagement;

namespace Atm360.Provisioning;

public interface IReleaseStore
{
    Task<Release?> GetAsync(Guid id, CancellationToken ct);

    /// <summary>Duplicate when the bank already has a release with this name and version.</summary>
    Task<CaseStoreOutcome> AddAsync(Release r, RecordEvent first, CancellationToken ct);

    /// <summary>Writes state, approval and the rings, and the history row, together, only if the revision still matches.</summary>
    Task<CaseStoreOutcome> ReplaceAsync(Release r, long expectedRevision, RecordEvent ev, CancellationToken ct);

    Task<IReadOnlyList<Release>> QueryAsync(ReleaseQuery q, FleetScope scope, int limit, CancellationToken ct);

    Task<IReadOnlyList<RecordEvent>> EventsAsync(Guid id, CancellationToken ct);
}

public sealed class InMemoryReleaseStore : IReleaseStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Release> _releases = [];
    private readonly List<RecordEvent> _events = [];
    private long _seq;

    public Task<Release?> GetAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_releases.GetValueOrDefault(id));
        }
    }

    public Task<CaseStoreOutcome> AddAsync(Release r, RecordEvent first, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_releases.Values.Any(x => string.Equals(x.BankCode, r.BankCode, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Name, r.Name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Version, r.Version, StringComparison.OrdinalIgnoreCase) && x.State != ReleaseState.Cancelled))
            {
                return Task.FromResult(CaseStoreOutcome.Duplicate);
            }

            _releases[r.Id] = r with { Seq = ++_seq };
            _events.Add(first);
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }

    public Task<CaseStoreOutcome> ReplaceAsync(Release r, long expectedRevision, RecordEvent ev, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_releases.TryGetValue(r.Id, out var cur))
            {
                return Task.FromResult(CaseStoreOutcome.NotFound);
            }

            if (cur.Revision != expectedRevision)
            {
                return Task.FromResult(CaseStoreOutcome.VersionConflict);
            }

            _releases[r.Id] = r with { Seq = cur.Seq };
            _events.Add(ev);
            return Task.FromResult(CaseStoreOutcome.Ok);
        }
    }

    public Task<IReadOnlyList<Release>> QueryAsync(ReleaseQuery q, FleetScope scope, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            IEnumerable<Release> rows = _releases.Values.Where(r => r.Seq > q.AfterSeq && ScopeRules.Allows(scope, r.BankCode, r.RegionCode, r.Vendor));
            if (q.BankCode is not null)
            {
                rows = rows.Where(r => string.Equals(r.BankCode, q.BankCode, StringComparison.OrdinalIgnoreCase));
            }

            if (q.RegionCode is not null)
            {
                rows = rows.Where(r => string.Equals(r.RegionCode, q.RegionCode, StringComparison.OrdinalIgnoreCase));
            }

            if (q.State is { } s)
            {
                rows = rows.Where(r => r.State == s);
            }

            IReadOnlyList<Release> l = [.. rows.OrderBy(r => r.Seq).Take(limit)];
            return Task.FromResult(l);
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
}

/// <summary>
/// Release plans: what is in a release, which change authorises it, and the rings it rolls through. The platform tracks the plan and who confirmed each ring.
/// It does not install anything: the work is done elsewhere (for example through Remote Operations, which has its own allow-list, approvals and signing) and people record the result here.
/// </summary>
public sealed class ReleaseService(IReleaseStore store, IChangeStore changes, ChangeService changeService, IReleaseItemVerifier verifier, ProvisioningOptions options, TimeProvider time)
{
    public async Task<FleetResult<Release>> CreateAsync(NewRelease n, string actor, FleetScope scope, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            return FleetResult<Release>.Fail(FleetError.Disabled, "Change and release management are not enabled.");
        }

        var errors = new List<string?>
        {
            AssetValidation.CheckText(actor, "actor", 128, true),
            AssetValidation.CheckText(n.Name, "Name", 100, true),
            AssetValidation.CheckText(n.Version, "Version", 40, true),
            AssetValidation.CheckText(n.Description, "Description", 1000, false),
            AssetValidation.CheckText(n.BankCode, "BankCode", 20, true),
            AssetValidation.CheckText(n.RegionCode, "RegionCode", 50, false),
        }.OfType<string>().ToList();
        if (n.Vendor is { } v && !Enum.IsDefined(v))
        {
            errors.Add("Vendor is not recognised.");
        }

        if (n.Items is null || n.Items.Count is < 1 or > 50)
        {
            errors.Add("A release needs between 1 and 50 items.");
        }
        else
        {
            foreach (var i in n.Items)
            {
                if (!Enum.IsDefined(i.Kind) || AssetValidation.CheckText(i.Reference, "item reference", 200, true) is not null || AssetValidation.CheckText(i.Description, "item description", 300, false) is not null)
                {
                    errors.Add("An item has an unknown kind, or a missing or too long reference or description.");
                    break;
                }
            }
        }

        if (n.Rings is null || n.Rings.Count is < 1 or > 8)
        {
            errors.Add("A release needs between 1 and 8 rings.");
        }
        else if (n.Rings.Any(r => AssetValidation.CheckText(r.Name, "ring name", 60, true) is not null || r.SoakHours is < 0 or > 720))
        {
            errors.Add("Each ring needs a name (up to 60 characters) and a soak time of 0 to 720 hours.");
        }

        if (errors.Count > 0)
        {
            return FleetResult<Release>.Fail(FleetError.Invalid, string.Join(" ", errors));
        }

        var bank = n.BankCode.Trim().ToUpperInvariant();
        var region = string.IsNullOrWhiteSpace(n.RegionCode) ? null : n.RegionCode.Trim();
        if (!ScopeRules.Allows(scope, bank, region, n.Vendor))
        {
            return FleetResult<Release>.Fail(FleetError.NotAllowed, "The bank, region or vendor is outside your scope.");
        }

        var change = await changes.GetAsync(n.ChangeId, ct);
        if (change is null || !string.Equals(change.BankCode, bank, StringComparison.OrdinalIgnoreCase) || !ScopeRules.Allows(scope, change.BankCode, change.RegionCode, change.Vendor))
        {
            return FleetResult<Release>.Fail(FleetError.Invalid, "The change was not found for this bank.");
        }

        var now = time.GetUtcNow();
        var r = new Release
        {
            Id = Guid.NewGuid(), Name = n.Name.Trim(), Version = n.Version.Trim(), Description = string.IsNullOrWhiteSpace(n.Description) ? null : n.Description.Trim(), BankCode = bank, RegionCode = region, Vendor = n.Vendor,
            ChangeId = n.ChangeId, CreatedBy = actor.Trim(), CreatedUtc = now, Items = [.. n.Items!.Select(i => new ReleaseItem(i.Kind, i.Reference.Trim(), i.Description?.Trim() ?? string.Empty))],
            Rings = [.. n.Rings!.Select((x, idx) => new ReleaseRing(idx + 1, x.Name.Trim(), x.SoakHours))],
        };
        return await store.AddAsync(r, new RecordEvent(r.Id, now, r.CreatedBy, "Created", null), ct) switch
        {
            CaseStoreOutcome.Ok => FleetResult<Release>.Success(await store.GetAsync(r.Id, ct) ?? r),
            CaseStoreOutcome.Duplicate => FleetResult<Release>.Fail(FleetError.Duplicate, "This bank already has a release with that name and version."),
            _ => FleetResult<Release>.Fail(FleetError.Conflict, "The release could not be saved."),
        };
    }

    public async Task<FleetResult<Release>> GetAsync(Guid id, FleetScope scope, CancellationToken ct)
    {
        var r = await store.GetAsync(id, ct);
        return r is null || !ScopeRules.Allows(scope, r.BankCode, r.RegionCode, r.Vendor) ? NotFound() : FleetResult<Release>.Success(r);
    }

    public async Task<(IReadOnlyList<Release> Items, long? Next)> ListAsync(ReleaseQuery q, FleetScope scope, CancellationToken ct)
    {
        var size = Math.Clamp(q.PageSize, 1, 500);
        var rows = await store.QueryAsync(q, scope, size + 1, ct);
        var items = rows.Take(size).ToList();
        return (items, rows.Count > size ? items[^1].Seq : null);
    }

    public async Task<FleetResult<IReadOnlyList<RecordEvent>>> EventsAsync(Guid id, FleetScope scope, CancellationToken ct)
    {
        var r = await GetAsync(id, scope, ct);
        return r.Ok ? FleetResult<IReadOnlyList<RecordEvent>>.Success(await store.EventsAsync(id, ct)) : FleetResult<IReadOnlyList<RecordEvent>>.Fail(r.Error, r.Message ?? string.Empty);
    }

    /// <summary>A second person approves a draft release. Its change must be approved and every item must check out (an approved firmware image or baseline).</summary>
    public async Task<FleetResult<Release>> ApproveAsync(Guid id, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        var got = await GetAsync(id, scope, ct);
        if (!got.Ok)
        {
            return got;
        }

        var r = got.Value!;
        if (AssetValidation.CheckText(actor, "actor", 128, true) is { } e)
        {
            return FleetResult<Release>.Fail(FleetError.Invalid, e);
        }

        if (r.State != ReleaseState.Draft)
        {
            return FleetResult<Release>.Fail(FleetError.NotAllowed, "Only a draft release can be approved.");
        }

        if (string.Equals(actor.Trim(), r.CreatedBy, StringComparison.OrdinalIgnoreCase))
        {
            return FleetResult<Release>.Fail(FleetError.NeedsApproval, "A release must be approved by someone other than the person who created it.");
        }

        var problem = await ChangeProblem(r, ct);
        if (problem is not null)
        {
            return FleetResult<Release>.Fail(FleetError.NotAllowed, problem);
        }

        foreach (var i in r.Items)
        {
            if (await verifier.VerifyAsync(i, ct) is { } bad)
            {
                return FleetResult<Release>.Fail(FleetError.NotAllowed, $"Item {i.Kind} {i.Reference}: {bad}");
            }
        }

        var now = time.GetUtcNow();
        return await Save(r with { State = ReleaseState.Approved, ApprovedBy = actor.Trim(), ApprovedUtc = now, Revision = r.Revision + 1 }, expectedRevision, new RecordEvent(r.Id, now, actor.Trim(), "Approved", null), ct);
    }

    /// <summary>
    /// Starts a ring. The release must be approved, the earlier ring must be done and its soak time over, the change must still be approved and the time must be inside its planned window,
    /// and no freeze window may apply now. Starting a ring only records it: the work happens outside this platform.
    /// </summary>
    public async Task<FleetResult<Release>> StartRingAsync(Guid id, int ringNo, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        var got = await GetAsync(id, scope, ct);
        if (!got.Ok)
        {
            return got;
        }

        var r = got.Value!;
        if (AssetValidation.CheckText(actor, "actor", 128, true) is { } e)
        {
            return FleetResult<Release>.Fail(FleetError.Invalid, e);
        }

        if (r.State is not (ReleaseState.Approved or ReleaseState.InProgress))
        {
            return FleetResult<Release>.Fail(FleetError.NotAllowed, $"A {r.State} release cannot start a ring.");
        }

        var ring = r.Rings.FirstOrDefault(x => x.No == ringNo);
        if (ring is null)
        {
            return FleetResult<Release>.Fail(FleetError.Invalid, "Unknown ring.");
        }

        if (ring.State != RingState.Pending || r.Rings.Any(x => x.State == RingState.Active))
        {
            return FleetResult<Release>.Fail(FleetError.NotAllowed, "The ring is not pending, or another ring is still active.");
        }

        var previous = r.Rings.Where(x => x.No < ringNo).OrderBy(x => x.No).ToList();
        if (previous.Any(x => x.State != RingState.Done))
        {
            return FleetResult<Release>.Fail(FleetError.NotAllowed, "Earlier rings must be done first.");
        }

        var now = time.GetUtcNow();
        if (previous.Count > 0 && previous[^1].DoneUtc is { } done && now < done.AddHours(previous[^1].SoakHours))
        {
            return FleetResult<Release>.Fail(FleetError.NotAllowed, $"Ring {previous[^1].No} is still soaking until {done.AddHours(previous[^1].SoakHours):u}.");
        }

        var problem = await ChangeProblem(r, ct);
        if (problem is not null)
        {
            return FleetResult<Release>.Fail(FleetError.NotAllowed, problem);
        }

        var change = (await changes.GetAsync(r.ChangeId, ct))!;
        if (now < change.PlannedStartUtc || now > change.PlannedEndUtc)
        {
            return FleetResult<Release>.Fail(FleetError.NotAllowed, "The time is outside the change's planned window.");
        }

        if (await changeService.FreezeFor(r.BankCode, r.RegionCode, now, now.AddMinutes(1), ct) is { } freeze && !(change.Type == ChangeType.Emergency && change.OverridesFreeze))
        {
            return FleetResult<Release>.Fail(FleetError.NotAllowed, $"A freeze window applies now: \"{freeze.Name}\".");
        }

        var next = r with { State = ReleaseState.InProgress, Rings = Replace(r.Rings, ring with { State = RingState.Active, StartedBy = actor.Trim(), StartedUtc = now }), Revision = r.Revision + 1 };
        return await Save(next, expectedRevision, new RecordEvent(r.Id, now, actor.Trim(), "RingStarted", ring.Name), ct);
    }

    /// <summary>Marks the active ring done. Finishing the last ring completes the release.</summary>
    public Task<FleetResult<Release>> CompleteRingAsync(Guid id, int ringNo, string? note, long expectedRevision, string actor, FleetScope scope, CancellationToken ct) =>
        FinishRing(id, ringNo, note, expectedRevision, actor, scope, true, ct);

    /// <summary>Marks the active ring failed. The release is halted and can only be cancelled.</summary>
    public Task<FleetResult<Release>> FailRingAsync(Guid id, int ringNo, string note, long expectedRevision, string actor, FleetScope scope, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(note) ? Task.FromResult(FleetResult<Release>.Fail(FleetError.Invalid, "A note saying what failed is needed.")) : FinishRing(id, ringNo, note, expectedRevision, actor, scope, false, ct);

    public async Task<FleetResult<Release>> CancelAsync(Guid id, string reason, long expectedRevision, string actor, FleetScope scope, CancellationToken ct)
    {
        var got = await GetAsync(id, scope, ct);
        if (!got.Ok)
        {
            return got;
        }

        var r = got.Value!;
        var text = AssetValidation.CheckText(actor, "actor", 128, true) ?? AssetValidation.CheckText(reason, "reason", 300, true);
        if (text is not null)
        {
            return FleetResult<Release>.Fail(FleetError.Invalid, text);
        }

        if (r.State is ReleaseState.Completed or ReleaseState.Cancelled)
        {
            return FleetResult<Release>.Fail(FleetError.NotAllowed, "This release is already finished.");
        }

        if (r.Rings.Any(x => x.State == RingState.Active))
        {
            return FleetResult<Release>.Fail(FleetError.NotAllowed, "Finish or fail the active ring first.");
        }

        var now = time.GetUtcNow();
        return await Save(r with { State = ReleaseState.Cancelled, CloseNote = reason.Trim(), Revision = r.Revision + 1 }, expectedRevision, new RecordEvent(r.Id, now, actor.Trim(), "Cancelled", reason.Trim()), ct);
    }

    private async Task<FleetResult<Release>> FinishRing(Guid id, int ringNo, string? note, long expectedRevision, string actor, FleetScope scope, bool success, CancellationToken ct)
    {
        var got = await GetAsync(id, scope, ct);
        if (!got.Ok)
        {
            return got;
        }

        var r = got.Value!;
        var text = AssetValidation.CheckText(actor, "actor", 128, true) ?? AssetValidation.CheckText(note, "note", 300, false);
        if (text is not null)
        {
            return FleetResult<Release>.Fail(FleetError.Invalid, text);
        }

        var ring = r.Rings.FirstOrDefault(x => x.No == ringNo);
        if (ring is null || ring.State != RingState.Active || r.State != ReleaseState.InProgress)
        {
            return FleetResult<Release>.Fail(FleetError.NotAllowed, "That ring is not active.");
        }

        var now = time.GetUtcNow();
        var rings = Replace(r.Rings, ring with { State = success ? RingState.Done : RingState.Failed, DoneUtc = now, Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim() });
        var state = !success ? ReleaseState.Halted : rings.All(x => x.State == RingState.Done) ? ReleaseState.Completed : ReleaseState.InProgress;
        return await Save(r with { State = state, Rings = rings, Revision = r.Revision + 1 }, expectedRevision, new RecordEvent(r.Id, now, actor.Trim(), success ? "RingDone" : "RingFailed", ring.Name), ct);
    }

    /// <summary>The change behind a release must exist, cover the release and still be approved (not implemented, failed or cancelled).</summary>
    private async Task<string?> ChangeProblem(Release r, CancellationToken ct)
    {
        var c = await changes.GetAsync(r.ChangeId, ct);
        if (c is null)
        {
            return "The authorising change was not found.";
        }

        return c.State != ChangeState.Approved ? $"The authorising change {c.Reference} is {c.State}, not Approved." : null;
    }

    private static IReadOnlyList<ReleaseRing> Replace(IReadOnlyList<ReleaseRing> rings, ReleaseRing updated) => [.. rings.Select(x => x.No == updated.No ? updated : x)];

    private async Task<FleetResult<Release>> Save(Release next, long expectedRevision, RecordEvent ev, CancellationToken ct) =>
        await store.ReplaceAsync(next, expectedRevision, ev, ct) switch
        {
            CaseStoreOutcome.Ok => FleetResult<Release>.Success(next),
            CaseStoreOutcome.NotFound => NotFound(),
            _ => FleetResult<Release>.Fail(FleetError.Conflict, "The release was changed by someone else. Reload and try again."),
        };

    private static FleetResult<Release> NotFound() => FleetResult<Release>.Fail(FleetError.NotFound, "Release not found.");
}
