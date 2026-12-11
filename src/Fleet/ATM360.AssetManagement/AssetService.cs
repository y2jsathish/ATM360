using System.Globalization;

namespace Atm360.AssetManagement;

/// <summary>
/// The rules for the asset repository. Every write checks scope, validates input, checks the version, and writes its history. Nothing in this class
/// sends anything to a terminal, and it has no reference to the device layers (a test checks that).
/// </summary>
public sealed class AssetService(IAssetStore store, FleetManagementOptions options, TimeProvider time)
{
    private AssetOptions Rules => options.Assets;

    public async Task<FleetResult<Asset>> RegisterAsync(RegisterAssetRequest r, string actor, FleetScope scope, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            return FleetResult<Asset>.Fail(FleetError.Disabled, "Fleet management is not enabled.");
        }

        if (AssetValidation.CheckText(actor, "actor", 128, true) is { } actorError)
        {
            return FleetResult<Asset>.Fail(FleetError.Invalid, actorError);
        }

        var errors = AssetValidation.Check(r, Rules);
        if (errors.Count > 0)
        {
            return FleetResult<Asset>.Fail(FleetError.Invalid, string.Join(" ", errors));
        }

        if (!scope.Allows(r.BankCode.Trim(), r.RegionCode.Trim(), r.Vendor))
        {
            return FleetResult<Asset>.Fail(FleetError.NotAllowed, "The bank, region or vendor is outside your scope.");
        }

        var now = time.GetUtcNow();
        var asset = new Asset
        {
            Id = Guid.NewGuid(),
            BankCode = r.BankCode.Trim().ToUpperInvariant(),
            RegionCode = r.RegionCode.Trim(),
            SiteCode = Clean(r.SiteCode),
            AssetTag = AssetValidation.NormaliseTag(r.AssetTag),
            Vendor = r.Vendor,
            Model = r.Model.Trim(),
            SerialNumber = AssetValidation.NormaliseSerial(r.SerialNumber),
            Ownership = r.Ownership,
            PurchaseOrder = Clean(r.PurchaseOrder),
            ReceivedUtc = r.ReceivedUtc,
            WarrantyEndUtc = r.WarrantyEndUtc,
            LeaseEndUtc = r.LeaseEndUtc,
            ServiceProvider = Clean(r.ServiceProvider),
            Notes = Clean(r.Notes),
            State = AssetState.Ordered,
            CreatedUtc = now,
            CreatedBy = actor.Trim(),
            ModifiedUtc = now,
        };

        var outcome = await store.AddAsync(asset, ct);
        if (outcome != StoreOutcome.Ok)
        {
            return Map<Asset>(outcome);
        }

        await store.AppendStateChangeAsync(new AssetStateChange(asset.Id, null, AssetState.Ordered, now, asset.CreatedBy, null, "Registered", null), ct);
        return FleetResult<Asset>.Success(asset);
    }

    public async Task<FleetResult<Asset>> GetAsync(Guid id, FleetScope scope, CancellationToken ct)
    {
        var a = await store.GetAsync(id, ct);
        return a is null || !scope.Allows(a) ? NotFound<Asset>() : FleetResult<Asset>.Success(a);
    }

    public async Task<FleetResult<AssetPage>> ListAsync(AssetQuery q, FleetScope scope, CancellationToken ct)
    {
        var size = Math.Clamp(q.PageSize, 1, Rules.MaxPageSize);
        var rows = await store.QueryAsync(q, scope, size + 1, ct);
        var items = rows.Take(size).ToList();
        long? next = rows.Count > size && items.Count > 0 ? items[^1].Seq : null;
        return FleetResult<AssetPage>.Success(new AssetPage(items, next));
    }

    public async Task<FleetResult<Asset>> UpdateAsync(Guid id, UpdateAssetRequest u, string actor, FleetScope scope, CancellationToken ct)
    {
        var cur = await store.GetAsync(id, ct);
        if (cur is null || !scope.Allows(cur))
        {
            return NotFound<Asset>();
        }

        if (AssetLifecycle.IsEnded(cur.State))
        {
            return FleetResult<Asset>.Fail(FleetError.NotAllowed, "A disposed or cancelled asset cannot be edited.");
        }

        var errors = new List<string?>
        {
            AssetValidation.CheckText(actor, "actor", 128, true),
            AssetValidation.CheckText(u.RegionCode, "RegionCode", 50, false),
            AssetValidation.CheckText(u.SiteCode, "SiteCode", 50, false),
            AssetValidation.CheckText(u.Model, "Model", 100, false),
            AssetValidation.CheckText(u.PurchaseOrder, "PurchaseOrder", 64, false),
            AssetValidation.CheckText(u.ServiceProvider, "ServiceProvider", 100, false),
            AssetValidation.CheckText(u.Notes, "Notes", 500, false),
        }.OfType<string>().ToList();
        if (u.Ownership is { } own && !Enum.IsDefined(own))
        {
            errors.Add("Ownership is not recognised.");
        }

        if (errors.Count > 0)
        {
            return FleetResult<Asset>.Fail(FleetError.Invalid, string.Join(" ", errors));
        }

        var now = time.GetUtcNow();
        var changes = new List<AssetFieldChange>();
        var next = cur;

        void Set(string field, string? oldV, string? newV, Func<Asset, Asset> apply)
        {
            if (newV is not null && !string.Equals(oldV, newV, StringComparison.Ordinal))
            {
                changes.Add(new AssetFieldChange(cur.Id, now, actor.Trim(), field, oldV, newV));
                next = apply(next);
            }
        }

        Set(nameof(Asset.RegionCode), cur.RegionCode, Clean(u.RegionCode), a => a with { RegionCode = Clean(u.RegionCode)! });
        Set(nameof(Asset.SiteCode), cur.SiteCode, Clean(u.SiteCode), a => a with { SiteCode = Clean(u.SiteCode) });
        Set(nameof(Asset.Model), cur.Model, Clean(u.Model), a => a with { Model = Clean(u.Model)! });
        Set(nameof(Asset.Ownership), cur.Ownership.ToString(), u.Ownership?.ToString(), a => a with { Ownership = u.Ownership!.Value });
        Set(nameof(Asset.PurchaseOrder), cur.PurchaseOrder, Clean(u.PurchaseOrder), a => a with { PurchaseOrder = Clean(u.PurchaseOrder) });
        Set(nameof(Asset.WarrantyEndUtc), Iso(cur.WarrantyEndUtc), Iso(u.WarrantyEndUtc), a => a with { WarrantyEndUtc = u.WarrantyEndUtc });
        Set(nameof(Asset.LeaseEndUtc), Iso(cur.LeaseEndUtc), Iso(u.LeaseEndUtc), a => a with { LeaseEndUtc = u.LeaseEndUtc });
        Set(nameof(Asset.ServiceProvider), cur.ServiceProvider, Clean(u.ServiceProvider), a => a with { ServiceProvider = Clean(u.ServiceProvider) });
        Set(nameof(Asset.Notes), cur.Notes, Clean(u.Notes), a => a with { Notes = Clean(u.Notes) });

        if (changes.Count == 0)
        {
            return cur.Version == u.ExpectedVersion ? FleetResult<Asset>.Success(cur) : FleetResult<Asset>.Fail(FleetError.Conflict, "The asset was changed by someone else.");
        }

        if (!scope.Allows(next))
        {
            return FleetResult<Asset>.Fail(FleetError.NotAllowed, "The new region is outside your scope.");
        }

        if (next.WarrantyEndUtc is { } w && next.ReceivedUtc is { } rec && w < rec)
        {
            return FleetResult<Asset>.Fail(FleetError.Invalid, "WarrantyEndUtc must not be before ReceivedUtc.");
        }

        next = next with { ModifiedUtc = now, Version = cur.Version + 1 };
        var outcome = await store.ReplaceAsync(next, u.ExpectedVersion, ct);
        if (outcome != StoreOutcome.Ok)
        {
            return Map<Asset>(outcome);
        }

        await store.AppendFieldChangesAsync(changes, ct);
        return FleetResult<Asset>.Success(next);
    }

    /// <summary>
    /// Moves an asset along the lifecycle. Moves into the states in <see cref="AssetOptions.RequireDualApprovalFor"/> need a reason and an approver who is a
    /// different person from the requester. Becoming Active needs a terminal id, so an active asset is always one that can be monitored.
    /// </summary>
    public async Task<FleetResult<Asset>> ChangeStateAsync(Guid id, AssetState to, long expectedVersion, string requestedBy, string? approvedBy, string? reason, string? changeRef, FleetScope scope, CancellationToken ct)
    {
        var cur = await store.GetAsync(id, ct);
        if (cur is null || !scope.Allows(cur))
        {
            return NotFound<Asset>();
        }

        var textError = AssetValidation.CheckText(requestedBy, "requestedBy", 128, true) ?? AssetValidation.CheckText(approvedBy, "approvedBy", 128, false)
            ?? AssetValidation.CheckText(reason, "reason", 300, false) ?? AssetValidation.CheckText(changeRef, "changeRef", 100, false);
        if (textError is not null)
        {
            return FleetResult<Asset>.Fail(FleetError.Invalid, textError);
        }

        if (!Enum.IsDefined(to) || !AssetLifecycle.CanMove(cur.State, to))
        {
            return FleetResult<Asset>.Fail(FleetError.NotAllowed, $"An asset cannot move from {cur.State} to {to}.");
        }

        if (Rules.RequireDualApprovalFor.Contains(to))
        {
            if (string.IsNullOrWhiteSpace(approvedBy) || string.Equals(approvedBy.Trim(), requestedBy.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return FleetResult<Asset>.Fail(FleetError.NeedsApproval, $"Moving to {to} needs an approver who is not the requester.");
            }

            if (string.IsNullOrWhiteSpace(reason))
            {
                return FleetResult<Asset>.Fail(FleetError.Invalid, $"Moving to {to} needs a reason.");
            }
        }

        if (to == AssetState.Active && string.IsNullOrWhiteSpace(cur.TerminalId))
        {
            return FleetResult<Asset>.Fail(FleetError.NotAllowed, "An asset needs a terminal id before it can become Active.");
        }

        var now = time.GetUtcNow();
        var next = cur with
        {
            State = to,
            ModifiedUtc = now,
            Version = cur.Version + 1,
            ReceivedUtc = to == AssetState.Received ? cur.ReceivedUtc ?? now : cur.ReceivedUtc,
            CommissionedUtc = to == AssetState.Active ? cur.CommissionedUtc ?? now : cur.CommissionedUtc,
        };
        var outcome = await store.ReplaceAsync(next, expectedVersion, ct);
        if (outcome != StoreOutcome.Ok)
        {
            return Map<Asset>(outcome);
        }

        await store.AppendStateChangeAsync(new AssetStateChange(id, cur.State, to, now, requestedBy.Trim(), Clean(approvedBy), Clean(reason), Clean(changeRef)), ct);
        return FleetResult<Asset>.Success(next);
    }

    /// <summary>Records which monitored terminal this machine is. It changes the record only; it does not touch the terminal.</summary>
    public async Task<FleetResult<Asset>> LinkTerminalAsync(Guid id, string terminalId, int? atmId, long expectedVersion, string actor, FleetScope scope, CancellationToken ct)
    {
        var cur = await store.GetAsync(id, ct);
        if (cur is null || !scope.Allows(cur))
        {
            return NotFound<Asset>();
        }

        var textError = AssetValidation.CheckText(terminalId, "terminalId", 32, true) ?? AssetValidation.CheckText(actor, "actor", 128, true);
        if (textError is not null)
        {
            return FleetResult<Asset>.Fail(FleetError.Invalid, textError);
        }

        if (AssetLifecycle.IsEnded(cur.State))
        {
            return FleetResult<Asset>.Fail(FleetError.NotAllowed, "A disposed or cancelled asset cannot be linked.");
        }

        var now = time.GetUtcNow();
        var tid = AssetValidation.NormaliseTerminalId(terminalId);
        var next = cur with { TerminalId = tid, AtmId = atmId, ModifiedUtc = now, Version = cur.Version + 1 };
        var outcome = await store.ReplaceAsync(next, expectedVersion, ct);
        if (outcome != StoreOutcome.Ok)
        {
            return Map<Asset>(outcome);
        }

        await store.AppendFieldChangesAsync([new AssetFieldChange(id, now, actor.Trim(), nameof(Asset.TerminalId), cur.TerminalId, tid)], ct);
        return FleetResult<Asset>.Success(next);
    }

    public Task<IReadOnlyList<AssetStateChange>> StateHistoryAsync(Guid id, CancellationToken ct) => store.StateHistoryAsync(id, ct);

    public Task<IReadOnlyList<AssetFieldChange>> FieldHistoryAsync(Guid id, CancellationToken ct) => store.FieldHistoryAsync(id, ct);

    /// <summary>
    /// Links every asset the report matched exactly and that has no terminal yet. Anything doubtful (mismatches, duplicates, unregistered terminals) is left
    /// for a person: reconciliation never creates, retires or moves an asset on its own.
    /// </summary>
    public async Task<int> ApplyLinksAsync(ReconciliationReport report, string actor, CancellationToken ct)
    {
        var linked = 0;
        foreach (var m in report.NewLinks)
        {
            var cur = await store.GetAsync(m.AssetId, ct);
            if (cur is null || cur.TerminalId is not null || AssetLifecycle.IsEnded(cur.State))
            {
                continue;
            }

            var r = await LinkTerminalAsync(m.AssetId, m.TerminalId, m.AtmId, cur.Version, actor, FleetScope.All, ct);
            if (r.Ok)
            {
                linked++;
            }
        }

        return linked;
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string? Iso(DateTimeOffset? d) => d?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static FleetResult<T> NotFound<T>() => FleetResult<T>.Fail(FleetError.NotFound, "The asset was not found.");

    private static FleetResult<T> Map<T>(StoreOutcome o) => o switch
    {
        StoreOutcome.NotFound => NotFound<T>(),
        StoreOutcome.VersionConflict => FleetResult<T>.Fail(FleetError.Conflict, "The asset was changed by someone else. Reload and try again."),
        StoreOutcome.DuplicateSerial => FleetResult<T>.Fail(FleetError.Duplicate, "Another asset from this vendor already has this serial number."),
        StoreOutcome.DuplicateTag => FleetResult<T>.Fail(FleetError.Duplicate, "Another asset in this bank already has this asset tag."),
        StoreOutcome.DuplicateTerminalLink => FleetResult<T>.Fail(FleetError.Duplicate, "Another asset is already linked to this terminal."),
        _ => FleetResult<T>.Fail(FleetError.Invalid, "The change was not applied."),
    };
}
