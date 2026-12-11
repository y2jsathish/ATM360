using Atm360.Api.Security;
using Atm360.AssetManagement;
using Atm360.Inventory;
using Atm360.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

public sealed record AssetDto(Guid Id, string Bank, string Region, string? Site, string AssetTag, string Vendor, string Model, string SerialNumber, string? TerminalId, string State, string Ownership,
    DateTimeOffset? ReceivedUtc, DateTimeOffset? CommissionedUtc, DateTimeOffset? WarrantyEndUtc, DateTimeOffset? LeaseEndUtc, string? PurchaseOrder, string? ServiceProvider, string? Notes, DateTimeOffset CreatedUtc,
    DateTimeOffset ModifiedUtc, long Version);

public sealed record RegisterAssetBody(string BankCode, string RegionCode, string? SiteCode, string AssetTag, string Vendor, string Model, string SerialNumber, string? Ownership, string? PurchaseOrder,
    DateTimeOffset? ReceivedUtc, DateTimeOffset? WarrantyEndUtc, DateTimeOffset? LeaseEndUtc, string? ServiceProvider, string? Notes);

public sealed record UpdateAssetBody(long ExpectedVersion, string? RegionCode, string? SiteCode, string? Model, string? Ownership, string? PurchaseOrder, DateTimeOffset? WarrantyEndUtc, DateTimeOffset? LeaseEndUtc, string? ServiceProvider, string? Notes);

public sealed record ChangeStateBody(string To, long ExpectedVersion, string? Reason, string? ChangeRef);

public sealed record LinkTerminalBody(string TerminalId, long ExpectedVersion);

public sealed record BankBody(string Code, string Name);

public sealed record RegionBody(string Code, string Name);

public sealed record SiteBody(string RegionCode, string Code, string Name, string? City, string? Country, double? Latitude, double? Longitude);

/// <summary>
/// Phase 18 fleet endpoints: assets, locations, inventory and reconciliation. Mapped only when <c>FleetManagement:Enabled</c> is true. Reads need Viewer and are limited to the
/// caller's banks, regions and vendors. Writes need Administrator. Nothing here sends anything to a terminal.
/// <para>
/// Moves into Decommissioning, Decommissioned, Disposed and Lost are refused here: they need a second, authenticated approver, and the approval workflow (18H and 18N)
/// is not built yet. A caller-supplied approver name would not be a control, so the API does not accept one.
/// </para>
/// </summary>
public static class FleetEndpoints
{
    public static void MapFleetEndpoints(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/fleet").WithTags("Fleet");

        g.MapGet("/assets", ListAssets).WithName("ListFleetAssets");
        g.MapGet("/assets/{id:guid}", async (Guid id, HttpContext h, AssetService s, IOptions<ApiOptions> o, CancellationToken ct) => Reply(await s.GetAsync(id, Scope(h, o.Value.Auth), ct), a => ToDto(a))).WithName("GetFleetAsset");
        g.MapGet("/assets/{id:guid}/history", History).WithName("GetFleetAssetHistory");
        g.MapPost("/assets", Register).RequireAuthorization(Policies.FleetAdministrator).WithName("RegisterFleetAsset");
        g.MapPatch("/assets/{id:guid}", Update).RequireAuthorization(Policies.FleetAdministrator).WithName("UpdateFleetAsset");
        g.MapPost("/assets/{id:guid}/state", ChangeState).RequireAuthorization(Policies.FleetAdministrator).WithName("ChangeFleetAssetState");
        g.MapPost("/assets/{id:guid}/terminal", Link).RequireAuthorization(Policies.FleetAdministrator).WithName("LinkFleetAssetTerminal");

        g.MapGet("/banks", async (HttpContext h, ILocationStore l, IOptions<ApiOptions> o, CancellationToken ct) =>
            TypedResults.Ok((await l.BanksAsync(ct)).Where(b => Scope(h, o.Value.Auth).Banks is not { } s || s.Contains(b.Code, StringComparer.OrdinalIgnoreCase)))).WithName("ListFleetBanks");
        g.MapGet("/banks/{bank}/regions", async (string bank, HttpContext h, ILocationStore l, IOptions<ApiOptions> o, CancellationToken ct) =>
            InBank(h, o, bank) ? TypedResults.Ok(await l.RegionsAsync(bank, ct)) : ReadEndpoints.NotFound()).WithName("ListFleetRegions");
        g.MapGet("/banks/{bank}/sites", async (string bank, HttpContext h, ILocationStore l, IOptions<ApiOptions> o, CancellationToken ct, string? region = null) =>
            InBank(h, o, bank) ? TypedResults.Ok(await l.SitesAsync(bank, region, ct)) : ReadEndpoints.NotFound()).WithName("ListFleetSites");
        g.MapPost("/banks", async (BankBody b, ILocationStore l, CancellationToken ct) =>
            Check(b.Code, 20, b.Name, 150) is { } e ? ReadEndpoints.Problem(400, e) : await l.AddBankAsync(new Bank(b.Code.Trim(), b.Name.Trim()), ct) ? TypedResults.Created($"/api/v1/fleet/banks/{b.Code.Trim().ToUpperInvariant()}", b) : ReadEndpoints.Problem(409, "That bank code already exists."))
            .RequireAuthorization(Policies.FleetAdministrator).WithName("CreateFleetBank");
        g.MapPost("/banks/{bank}/regions", async (string bank, RegionBody b, ILocationStore l, CancellationToken ct) =>
            Check(b.Code, 50, b.Name, 150) is { } e ? ReadEndpoints.Problem(400, e) : await l.AddRegionAsync(new Region(bank.Trim(), b.Code.Trim(), b.Name.Trim()), ct) ? TypedResults.Created($"/api/v1/fleet/banks/{bank}/regions", b) : ReadEndpoints.Problem(409, "The bank does not exist or the region code already exists."))
            .RequireAuthorization(Policies.FleetAdministrator).WithName("CreateFleetRegion");
        g.MapPost("/banks/{bank}/sites", async (string bank, SiteBody b, ILocationStore l, CancellationToken ct) =>
            Check(b.Code, 50, b.Name, 150) is { } e ? ReadEndpoints.Problem(400, e) : await l.AddSiteAsync(new Site(bank.Trim(), b.RegionCode.Trim(), b.Code.Trim(), b.Name.Trim(), b.City, b.Country, b.Latitude, b.Longitude), ct) ? TypedResults.Created($"/api/v1/fleet/banks/{bank}/sites", b) : ReadEndpoints.Problem(409, "The bank or region does not exist or the site code already exists."))
            .RequireAuthorization(Policies.FleetAdministrator).WithName("CreateFleetSite");

        g.MapGet("/assets/{id:guid}/inventory", AssetInventory).WithName("GetFleetAssetInventory");
        g.MapGet("/inventory/versions", Versions).RequireAuthorization(Policies.Supervisor).WithName("GetFleetSoftwareVersions");
        g.MapGet("/inventory/firmware", Firmware).RequireAuthorization(Policies.Supervisor).WithName("GetFleetFirmwareSummary");

        g.MapGet("/reconciliation", Reconcile).RequireAuthorization(Policies.Supervisor).WithName("GetFleetReconciliation");
        g.MapPost("/reconciliation/apply", ApplyReconciliation).RequireAuthorization(Policies.FleetAdministrator).WithName("ApplyFleetReconciliation");
    }

    /// <summary>Bank, region and vendor visibility. Deny by default: nothing is shown without the all-scope claim or at least one bank claim plus region or vendor access.</summary>
    internal static FleetScope Scope(HttpContext h, AuthOptions a)
    {
        var s = ScopeContext.From(h.User, a);
        if (s.All)
        {
            return FleetScope.All;
        }

        var banks = h.User.FindAll(a.BankClaim).Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!s.HasAnyAccess || banks.Count == 0)
        {
            return new FleetScope(new HashSet<string>(), new HashSet<string>(), new HashSet<FleetVendor>());
        }

        return new FleetScope(banks, s.Regions.Count > 0 ? new HashSet<string>(s.Regions, StringComparer.OrdinalIgnoreCase) : null, s.Vendors.Count > 0 ? s.Vendors.Select(v => (FleetVendor)v).ToHashSet() : null);
    }

    private static bool InBank(HttpContext h, IOptions<ApiOptions> o, string bank) => Scope(h, o.Value.Auth).Banks is not { } s || s.Contains(bank, StringComparer.OrdinalIgnoreCase);

    private static string? Check(string code, int codeMax, string name, int nameMax) =>
        AssetValidation.CheckText(code, "Code", codeMax, true) ?? AssetValidation.CheckText(name, "Name", nameMax, true);

    private static string Actor(HttpContext h, AuthOptions a) => h.User.ActorName(a);

    private static AssetDto ToDto(Asset a) => new(a.Id, a.BankCode, a.RegionCode, a.SiteCode, a.AssetTag, a.Vendor.ToString(), a.Model, a.SerialNumber, a.TerminalId, a.State.ToString(), a.Ownership.ToString(),
        a.ReceivedUtc, a.CommissionedUtc, a.WarrantyEndUtc, a.LeaseEndUtc, a.PurchaseOrder, a.ServiceProvider, a.Notes, a.CreatedUtc, a.ModifiedUtc, a.Version);

    private static IResult Reply<T>(FleetResult<T> r, Func<T, object> map)
    {
        if (r.Ok)
        {
            return TypedResults.Ok(map(r.Value!));
        }

        return r.Error switch
        {
            FleetError.NotFound or FleetError.Disabled => ReadEndpoints.NotFound(),
            FleetError.Conflict or FleetError.Duplicate => ReadEndpoints.Problem(409, r.Message ?? "Conflict."),
            FleetError.NotAllowed or FleetError.NeedsApproval => ReadEndpoints.Problem(403, r.Message ?? "Not allowed."),
            _ => ReadEndpoints.Problem(400, r.Message ?? "Invalid request."),
        };
    }

    private static bool TryEnum<T>(string? text, out T value) where T : struct, Enum => Enum.TryParse(text, true, out value) && Enum.IsDefined(value);

    private static async Task<IResult> ListAssets(HttpContext h, AssetService s, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, string? region = null, string? vendor = null, string? state = null, string? q = null, long? after = null, int? size = null)
    {
        FleetVendor? v = null;
        AssetState? st = null;
        if (vendor is not null)
        {
            if (!TryEnum<FleetVendor>(vendor, out var pv))
            {
                return ReadEndpoints.Problem(400, "Unknown vendor.");
            }

            v = pv;
        }

        if (state is not null)
        {
            if (!TryEnum<AssetState>(state, out var ps))
            {
                return ReadEndpoints.Problem(400, "Unknown state.");
            }

            st = ps;
        }

        var page = await s.ListAsync(new AssetQuery { BankCode = bank, RegionCode = region, Vendor = v, State = st, Text = q, AfterSeq = Math.Max(0, after ?? 0), PageSize = size ?? 100 }, Scope(h, o.Value.Auth), ct);
        return TypedResults.Ok(new { items = page.Value!.Items.Select(ToDto).ToList(), next = page.Value.NextAfterSeq });
    }

    private static async Task<IResult> History(Guid id, HttpContext h, AssetService s, IOptions<ApiOptions> o, CancellationToken ct)
    {
        if (!(await s.GetAsync(id, Scope(h, o.Value.Auth), ct)).Ok)
        {
            return ReadEndpoints.NotFound();
        }

        var states = (await s.StateHistoryAsync(id, ct)).Select(x => new { from = x.From?.ToString(), to = x.To.ToString(), at = x.AtUtc, by = x.RequestedBy, approvedBy = x.ApprovedBy, reason = x.Reason, changeRef = x.ChangeRef });
        var fields = (await s.FieldHistoryAsync(id, ct)).Select(x => new { at = x.AtUtc, by = x.ChangedBy, field = x.Field, oldValue = x.OldValue, newValue = x.NewValue });
        return TypedResults.Ok(new { states, fields });
    }

    private static async Task<IResult> Register(RegisterAssetBody b, HttpContext h, AssetService s, IOptions<ApiOptions> o, CancellationToken ct)
    {
        if (!TryEnum<FleetVendor>(b.Vendor, out var vendor))
        {
            return ReadEndpoints.Problem(400, "Unknown vendor.");
        }

        var ownership = OwnershipType.Owned;
        if (b.Ownership is not null && !TryEnum(b.Ownership, out ownership))
        {
            return ReadEndpoints.Problem(400, "Unknown ownership.");
        }

        var r = await s.RegisterAsync(new RegisterAssetRequest
        {
            BankCode = b.BankCode ?? string.Empty, RegionCode = b.RegionCode ?? string.Empty, SiteCode = b.SiteCode, AssetTag = b.AssetTag ?? string.Empty, Vendor = vendor, Model = b.Model ?? string.Empty,
            SerialNumber = b.SerialNumber ?? string.Empty, Ownership = ownership, PurchaseOrder = b.PurchaseOrder, ReceivedUtc = b.ReceivedUtc, WarrantyEndUtc = b.WarrantyEndUtc, LeaseEndUtc = b.LeaseEndUtc,
            ServiceProvider = b.ServiceProvider, Notes = b.Notes,
        }, Actor(h, o.Value.Auth), Scope(h, o.Value.Auth), ct);
        if (r.Ok)
        {
            return TypedResults.Created($"/api/v1/fleet/assets/{r.Value!.Id}", ToDto(r.Value));
        }

        return Reply(r, a => ToDto(a));
    }

    private static async Task<IResult> Update(Guid id, UpdateAssetBody b, HttpContext h, AssetService s, IOptions<ApiOptions> o, CancellationToken ct)
    {
        OwnershipType? own = null;
        if (b.Ownership is not null)
        {
            if (!TryEnum<OwnershipType>(b.Ownership, out var parsed))
            {
                return ReadEndpoints.Problem(400, "Unknown ownership.");
            }

            own = parsed;
        }

        return Reply(await s.UpdateAsync(id, new UpdateAssetRequest
        {
            ExpectedVersion = b.ExpectedVersion, RegionCode = b.RegionCode, SiteCode = b.SiteCode, Model = b.Model, Ownership = own, PurchaseOrder = b.PurchaseOrder, WarrantyEndUtc = b.WarrantyEndUtc,
            LeaseEndUtc = b.LeaseEndUtc, ServiceProvider = b.ServiceProvider, Notes = b.Notes,
        }, Actor(h, o.Value.Auth), Scope(h, o.Value.Auth), ct), a => ToDto(a));
    }

    private static async Task<IResult> ChangeState(Guid id, ChangeStateBody b, HttpContext h, AssetService s, FleetManagementOptions fleet, IOptions<ApiOptions> o, CancellationToken ct)
    {
        if (!TryEnum<AssetState>(b.To, out var to))
        {
            return ReadEndpoints.Problem(400, "Unknown state.");
        }

        if (fleet.Assets.RequireDualApprovalFor.Contains(to))
        {
            return ReadEndpoints.Problem(403, $"Moving an asset to {to} needs a second, authenticated approver. Use a decommissioning case (POST /api/v1/fleet/cases, when FleetManagement:Provisioning is enabled): it records the second approver from their own login. This endpoint does not make the move.");
        }

        return Reply(await s.ChangeStateAsync(id, to, b.ExpectedVersion, Actor(h, o.Value.Auth), null, b.Reason, b.ChangeRef, Scope(h, o.Value.Auth), ct), a => ToDto(a));
    }

    private static async Task<IResult> Link(Guid id, LinkTerminalBody b, HttpContext h, AssetService s, IOptions<ApiOptions> o, Atm360DbContext db, CancellationToken ct)
    {
        var tid = (b.TerminalId ?? string.Empty).Trim();
        var atm = await db.Atms.AsNoTracking().Where(a => a.TerminalId == tid).Select(a => (int?)a.AtmId).FirstOrDefaultAsync(ct);
        return Reply(await s.LinkTerminalAsync(id, tid, atm, b.ExpectedVersion, Actor(h, o.Value.Auth), Scope(h, o.Value.Auth), ct), a => ToDto(a));
    }

    private static async Task<IResult> AssetInventory(Guid id, HttpContext h, AssetService s, InventoryService inv, IOptions<ApiOptions> o, CancellationToken ct, int? changes = null)
    {
        if (!(await s.GetAsync(id, Scope(h, o.Value.Auth), ct)).Ok)
        {
            return ReadEndpoints.NotFound();
        }

        var hw = (await inv.HardwareAsync(id, ct)).Select(x => new { @class = x.Class.ToString(), x.LogicalName, x.Manufacturer, x.Model, x.SerialNumber, x.FirmwareVersion, x.FirstSeenUtc, x.LastSeenUtc, current = x.IsCurrent });
        var sw = (await inv.SoftwareAsync(id, ct)).Select(x => new { kind = x.Kind.ToString(), x.Name, x.Version, x.FirstSeenUtc, x.LastSeenUtc, current = x.IsCurrent });
        var ch = (await inv.ChangesAsync(id, changes ?? 50, ct)).Select(x => new { at = x.AtUtc, type = x.Type.ToString(), x.Subject, x.OldValue, x.NewValue });
        return TypedResults.Ok(new { hardware = hw, software = sw, changes = ch });
    }

    private static async Task<IResult> Versions(HttpContext h, InventoryService inv, IOptions<ApiOptions> o, CancellationToken ct, string kind = "Agent", string name = "ATM360 Agent", string? minimum = null, string? bank = null, string? region = null, string? vendor = null)
    {
        if (!TryEnum<SoftwareKind>(kind, out var k))
        {
            return ReadEndpoints.Problem(400, "Unknown software kind.");
        }

        var filter = Filter(bank, region, vendor, out var bad);
        return bad ? ReadEndpoints.Problem(400, "Unknown vendor.") : TypedResults.Ok(await inv.VersionsAsync(Scope(h, o.Value.Auth), filter, k, name, minimum, ct));
    }

    private static async Task<IResult> Firmware(HttpContext h, InventoryService inv, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, string? region = null, string? vendor = null)
    {
        var filter = Filter(bank, region, vendor, out var bad);
        return bad ? ReadEndpoints.Problem(400, "Unknown vendor.") : TypedResults.Ok((await inv.FirmwareAsync(Scope(h, o.Value.Auth), filter, ct)).Select(f => new { @class = f.Class.ToString(), f.Manufacturer, f.Model, f.FirmwareVersion, f.Components }));
    }

    private static AssetQuery Filter(string? bank, string? region, string? vendor, out bool bad)
    {
        bad = false;
        FleetVendor? v = null;
        if (vendor is not null)
        {
            if (TryEnum<FleetVendor>(vendor, out var pv))
            {
                v = pv;
            }
            else
            {
                bad = true;
            }
        }

        return new AssetQuery { BankCode = bank, RegionCode = region, Vendor = v };
    }

    private static async Task<ReconciliationReport> Compare(HttpContext h, AssetService s, Atm360DbContext db, AuthOptions auth, CancellationToken ct)
    {
        var scope = Scope(h, auth);
        var assets = new List<Asset>();
        long after = 0;
        while (true)
        {
            var page = (await s.ListAsync(new AssetQuery { AfterSeq = after, PageSize = 500 }, scope, ct)).Value!;
            assets.AddRange(page.Items);
            if (page.NextAfterSeq is not { } n)
            {
                break;
            }

            after = n;
        }

        // Only terminals in the caller's region and vendor scope are compared, so the report cannot reveal terminals outside it.
        var terminals = await db.Atms.AsNoTracking().Where(a => a.IsActive).Select(a => new { a.TerminalId, a.AtmId, a.Region, Vendor = a.Vendor.VendorType }).ToListAsync(ct);
        var monitored = terminals.Where(t => scope.Regions is null || scope.Regions.Contains(t.Region, StringComparer.OrdinalIgnoreCase)).Where(t => scope.Vendors is null || scope.Vendors.Contains((FleetVendor)t.Vendor))
            .Select(t => new MonitoredTerminal(t.TerminalId, t.AtmId, (FleetVendor)t.Vendor, null, t.Region)).ToList();
        return AssetReconciler.Compare(assets, monitored);
    }

    private const string AllBanksOnly = "Reconciliation compares assets with every monitored terminal, and terminals are not tagged with a bank, so it needs all-bank scope.";

    private static async Task<IResult> Reconcile(HttpContext h, AssetService s, Atm360DbContext db, IOptions<ApiOptions> o, CancellationToken ct)
    {
        if (Scope(h, o.Value.Auth).Banks is not null)
        {
            return ReadEndpoints.Problem(403, AllBanksOnly);
        }

        var r = await Compare(h, s, db, o.Value.Auth, ct);
        return TypedResults.Ok(new
        {
            assetsChecked = r.AssetsChecked,
            terminalsChecked = r.TerminalsChecked,
            proposedLinks = r.NewLinks.Select(l => new { l.AssetId, l.TerminalId, l.Basis }),
            findings = r.Findings.Select(f => new { issue = f.Issue.ToString(), f.TerminalId, f.AssetId, f.Detail }),
        });
    }

    private static async Task<IResult> ApplyReconciliation(HttpContext h, AssetService s, Atm360DbContext db, IOptions<ApiOptions> o, CancellationToken ct)
    {
        if (Scope(h, o.Value.Auth).Banks is not null)
        {
            return ReadEndpoints.Problem(403, AllBanksOnly);
        }

        var r = await Compare(h, s, db, o.Value.Auth, ct);
        var linked = await s.ApplyLinksAsync(r, Actor(h, o.Value.Auth), ct);
        return TypedResults.Ok(new { linked, leftForReview = r.Findings.Count });
    }
}
