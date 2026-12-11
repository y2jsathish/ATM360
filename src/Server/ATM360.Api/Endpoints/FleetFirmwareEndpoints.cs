using Atm360.Api.Security;
using Atm360.AssetManagement;
using Atm360.FirmwareManagement;
using Atm360.Inventory;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

public sealed record RegisterFirmwareBody(string Vendor, string Class, string? Manufacturer, string ModelPattern, string FirmwareVersion, string Sha256, long SizeBytes, string StorageRef, string? ReleaseNotesRef, string? MinCurrentVersion);

public sealed record RevisionBody(long ExpectedRevision);

public sealed record RetireBody(string To, string Reason, long ExpectedRevision);

public sealed record RuleBody(string Kind, string Subject, string Op, string Expected, string? Severity);

public sealed record ScopeBody(string? Bank, string? Region, string? Vendor, string? ModelPattern);

public sealed record CreateBaselineBody(string Name, ScopeBody? Scope, List<RuleBody> Rules);

/// <summary>
/// Phase 18D/18E: firmware catalogue, firmware advice, configuration baselines and drift. Mapped only when <c>FleetManagement:Firmware:Enabled</c> is true. Writes need Administrator.
/// Approval uses the authenticated caller: a release or baseline cannot be approved by the person who created it, and the approver is never taken from the request body.
/// Advice and drift are read-only comparisons; nothing here sends a file or a setting to a terminal.
/// </summary>
public static class FleetFirmwareEndpoints
{
    private const int DefaultAssets = 500;
    private const int MaxAssets = 2000;

    public static void MapFleetFirmwareEndpoints(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/fleet").WithTags("Fleet firmware and configuration");

        g.MapGet("/firmware", ListFirmware).WithName("ListFleetFirmware");
        g.MapGet("/firmware/{id:guid}", async (Guid id, FirmwareCatalogue c, CancellationToken ct) => await c.GetAsync(id, ct) is { } i ? TypedResults.Ok(ToDto(i)) : ReadEndpoints.NotFound()).WithName("GetFleetFirmware");
        g.MapPost("/firmware", RegisterFirmware).RequireAuthorization(Policies.FleetAdministrator).WithName("RegisterFleetFirmware");
        g.MapPost("/firmware/{id:guid}/approve", async (Guid id, RevisionBody b, HttpContext h, FirmwareCatalogue c, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await c.ApproveAsync(id, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("ApproveFleetFirmware");
        g.MapPost("/firmware/{id:guid}/retire", async (Guid id, RetireBody b, HttpContext h, FirmwareCatalogue c, IOptions<ApiOptions> o, CancellationToken ct) =>
            !Enum.TryParse<ReleaseStatus>(b.To, true, out var to) || to is not (ReleaseStatus.Deprecated or ReleaseStatus.Revoked)
                ? ReadEndpoints.Problem(400, "To must be Deprecated or Revoked.")
                : Reply(await c.RetireAsync(id, b.ExpectedRevision, to, b.Reason ?? string.Empty, h.User.ActorName(o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("RetireFleetFirmware");
        g.MapGet("/firmware/advice", Advice).RequireAuthorization(Policies.Supervisor).WithName("GetFleetFirmwareAdvice");

        g.MapGet("/baselines", async (BaselineService s, CancellationToken ct, string? status = null) =>
            status is not null && !Enum.TryParse<ReleaseStatus>(status, true, out _) ? ReadEndpoints.Problem(400, "Unknown status.")
                : TypedResults.Ok((await s.ListAsync(status is null ? null : Enum.Parse<ReleaseStatus>(status, true), ct)).Select(ToDto))).WithName("ListFleetBaselines");
        g.MapGet("/baselines/{id:guid}", async (Guid id, BaselineService s, CancellationToken ct) => await s.GetAsync(id, ct) is { } b ? TypedResults.Ok(ToDto(b)) : ReadEndpoints.NotFound()).WithName("GetFleetBaseline");
        g.MapPost("/baselines", CreateBaseline).RequireAuthorization(Policies.FleetAdministrator).WithName("CreateFleetBaseline");
        g.MapPost("/baselines/{id:guid}/approve", async (Guid id, RevisionBody b, HttpContext h, BaselineService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.ApproveAsync(id, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("ApproveFleetBaseline");
        g.MapPost("/baselines/{id:guid}/retire", async (Guid id, RevisionBody b, BaselineService s, CancellationToken ct) =>
            Reply(await s.RetireAsync(id, b.ExpectedRevision, ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("RetireFleetBaseline");

        g.MapGet("/assets/{id:guid}/drift", AssetDrift).WithName("GetFleetAssetDrift");
        g.MapGet("/drift", FleetDrift).RequireAuthorization(Policies.Supervisor).WithName("GetFleetDrift");
    }

    private static object ToDto(FirmwareImage i) => new
    {
        i.Id, vendor = i.Vendor.ToString(), @class = i.Class.ToString(), i.Manufacturer, i.ModelPattern, i.FirmwareVersion, i.Sha256, i.SizeBytes, i.StorageRef, i.ReleaseNotesRef, i.MinCurrentVersion,
        status = i.Status.ToString(), i.StatusReason, i.CreatedBy, i.CreatedUtc, i.ApprovedBy, i.ApprovedUtc, revision = i.Revision,
    };

    private static object ToDto(ConfigBaseline b) => new
    {
        b.Id, b.Name, scope = new { bank = b.Scope.BankCode, region = b.Scope.RegionCode, vendor = b.Scope.Vendor?.ToString(), modelPattern = b.Scope.ModelPattern },
        rules = b.Rules.Select(r => new { kind = r.Kind.ToString(), r.Subject, op = r.Op.ToString(), r.Expected, severity = r.Severity.ToString() }),
        status = b.Status.ToString(), b.CreatedBy, b.CreatedUtc, b.ApprovedBy, b.ApprovedUtc, revision = b.Revision,
    };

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

    private static async Task<IResult> ListFirmware(FirmwareCatalogue c, CancellationToken ct, string? vendor = null, string? @class = null, string? status = null)
    {
        FleetVendor? v = null;
        ComponentClass? k = null;
        ReleaseStatus? s = null;
        if (vendor is not null)
        {
            if (!Enum.TryParse<FleetVendor>(vendor, true, out var pv)) { return ReadEndpoints.Problem(400, "Unknown vendor."); }
            v = pv;
        }

        if (@class is not null)
        {
            if (!Enum.TryParse<ComponentClass>(@class, true, out var pk)) { return ReadEndpoints.Problem(400, "Unknown class."); }
            k = pk;
        }

        if (status is not null)
        {
            if (!Enum.TryParse<ReleaseStatus>(status, true, out var ps)) { return ReadEndpoints.Problem(400, "Unknown status."); }
            s = ps;
        }

        return TypedResults.Ok((await c.ListAsync(v, k, s, ct)).Select(ToDto));
    }

    private static async Task<IResult> RegisterFirmware(RegisterFirmwareBody b, HttpContext h, FirmwareCatalogue c, IOptions<ApiOptions> o, CancellationToken ct)
    {
        if (!Enum.TryParse<FleetVendor>(b.Vendor, true, out var vendor) || !Enum.TryParse<ComponentClass>(b.Class, true, out var cls))
        {
            return ReadEndpoints.Problem(400, "Unknown vendor or class.");
        }

        var r = await c.RegisterAsync(new RegisterFirmwareRequest
        {
            Vendor = vendor, Class = cls, Manufacturer = b.Manufacturer, ModelPattern = b.ModelPattern ?? string.Empty, FirmwareVersion = b.FirmwareVersion ?? string.Empty, Sha256 = b.Sha256 ?? string.Empty,
            SizeBytes = b.SizeBytes, StorageRef = b.StorageRef ?? string.Empty, ReleaseNotesRef = b.ReleaseNotesRef, MinCurrentVersion = b.MinCurrentVersion,
        }, h.User.ActorName(o.Value.Auth), ct);
        return r.Ok ? TypedResults.Created($"/api/v1/fleet/firmware/{r.Value!.Id}", ToDto(r.Value)) : Reply(r, ToDto);
    }

    private static async Task<IResult> CreateBaseline(CreateBaselineBody b, HttpContext h, BaselineService s, IOptions<ApiOptions> o, CancellationToken ct)
    {
        var rules = new List<BaselineRule>();
        foreach (var r in b.Rules ?? [])
        {
            if (!Enum.TryParse<RuleKind>(r.Kind, true, out var kind) || !Enum.TryParse<RuleOp>(r.Op, true, out var op) || !Enum.TryParse<Severity>(r.Severity ?? "Warning", true, out var sev))
            {
                return ReadEndpoints.Problem(400, "A rule has an unknown kind, op or severity.");
            }

            rules.Add(new BaselineRule(kind, r.Subject ?? string.Empty, op, r.Expected ?? string.Empty, sev));
        }

        FleetVendor? vendor = null;
        if (b.Scope?.Vendor is { } vn)
        {
            if (!Enum.TryParse<FleetVendor>(vn, true, out var pv)) { return ReadEndpoints.Problem(400, "Unknown vendor in scope."); }
            vendor = pv;
        }

        var scope = new BaselineScope(b.Scope?.Bank, b.Scope?.Region, vendor, b.Scope?.ModelPattern);
        var result = await s.CreateAsync(b.Name ?? string.Empty, scope, rules, h.User.ActorName(o.Value.Auth), ct);
        return result.Ok ? TypedResults.Created($"/api/v1/fleet/baselines/{result.Value!.Id}", ToDto(result.Value)) : Reply(result, ToDto);
    }

    private static async Task<(List<Asset> Assets, bool Truncated)> Assets(HttpContext h, AssetService svc, IOptions<ApiOptions> o, string? bank, string? region, FleetVendor? vendor, int take, CancellationToken ct)
    {
        var scope = FleetEndpoints.Scope(h, o.Value.Auth);
        var list = new List<Asset>();
        long after = 0;
        while (list.Count < take)
        {
            var page = (await svc.ListAsync(new AssetQuery { BankCode = bank, RegionCode = region, Vendor = vendor, AfterSeq = after, PageSize = 500 }, scope, ct)).Value!;
            list.AddRange(page.Items.Where(a => !AssetLifecycle.IsEnded(a.State)));
            if (page.NextAfterSeq is not { } n)
            {
                return (list, false);
            }

            after = n;
        }

        return (list.Take(take).ToList(), true);
    }

    private static async Task<IResult> Advice(HttpContext h, AssetService svc, IInventoryStore inv, FirmwareCatalogue cat, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, string? region = null, string? vendor = null, int? take = null)
    {
        FleetVendor? v = null;
        if (vendor is not null)
        {
            if (!Enum.TryParse<FleetVendor>(vendor, true, out var pv)) { return ReadEndpoints.Problem(400, "Unknown vendor."); }
            v = pv;
        }

        var (assets, truncated) = await Assets(h, svc, o, bank, region, v, Math.Clamp(take ?? DefaultAssets, 1, MaxAssets), ct);
        var hardware = await inv.HardwareForAssetsAsync(assets.Select(a => a.Id).ToList(), ct);
        var findings = FirmwareAdvisor.Evaluate(assets, hardware, await cat.ListAsync(null, null, null, ct));
        var terminals = assets.ToDictionary(a => a.Id, a => a.TerminalId);
        return TypedResults.Ok(new
        {
            assetsChecked = assets.Count,
            truncated,
            summary = findings.GroupBy(f => f.Kind).ToDictionary(g => g.Key.ToString(), g => g.Count()),
            findings = findings.OrderBy(f => f.Kind).Take(1000).Select(f => new
            {
                kind = f.Kind.ToString(), f.AssetId, terminalId = terminals.GetValueOrDefault(f.AssetId), f.LogicalName, @class = f.Class.ToString(), f.Model, f.Installed, f.TargetImageId, f.TargetVersion, f.Detail,
            }),
        });
    }

    private static object DriftDto(DriftResult d) => new { d.AssetId, baseline = d.BaselineName, d.BaselineId, d.Item, rule = new { kind = d.Rule.Kind.ToString(), d.Rule.Subject, op = d.Rule.Op.ToString(), d.Rule.Expected, severity = d.Rule.Severity.ToString() }, status = d.Status.ToString(), d.Actual };

    private static async Task<IResult> AssetDrift(Guid id, HttpContext h, AssetService svc, InventoryService inv, BaselineService baselines, IOptions<ApiOptions> o, CancellationToken ct)
    {
        var a = await svc.GetAsync(id, FleetEndpoints.Scope(h, o.Value.Auth), ct);
        if (!a.Ok)
        {
            return ReadEndpoints.NotFound();
        }

        var results = DriftEvaluator.Evaluate(a.Value!, await inv.HardwareAsync(id, ct), await inv.SoftwareAsync(id, ct), await baselines.ListAsync(ReleaseStatus.Approved, ct));
        return TypedResults.Ok(results.Select(DriftDto));
    }

    private static async Task<IResult> FleetDrift(HttpContext h, AssetService svc, InventoryService inv, BaselineService baselines, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, string? region = null, string? vendor = null, int? take = null)
    {
        FleetVendor? v = null;
        if (vendor is not null)
        {
            if (!Enum.TryParse<FleetVendor>(vendor, true, out var pv)) { return ReadEndpoints.Problem(400, "Unknown vendor."); }
            v = pv;
        }

        var (assets, truncated) = await Assets(h, svc, o, bank, region, v, Math.Clamp(take ?? DefaultAssets, 1, MaxAssets), ct);
        var approved = await baselines.ListAsync(ReleaseStatus.Approved, ct);
        var all = new List<DriftResult>();
        foreach (var a in assets)
        {
            all.AddRange(DriftEvaluator.Evaluate(a, await inv.HardwareAsync(a.Id, ct), await inv.SoftwareAsync(a.Id, ct), approved));
        }

        var drifted = all.Where(r => r.Status == DriftStatus.Drifted).ToList();
        return TypedResults.Ok(new
        {
            assetsChecked = assets.Count,
            truncated,
            checks = all.Count,
            compliant = all.Count(r => r.Status == DriftStatus.Compliant),
            drifted = drifted.Count,
            notReported = all.Count(r => r.Status == DriftStatus.NotReported),
            assetsDrifted = drifted.Select(r => r.AssetId).Distinct().Count(),
            byBaseline = approved.Select(b => new { b.Id, b.Name, drifted = drifted.Count(r => r.BaselineId == b.Id), assets = drifted.Where(r => r.BaselineId == b.Id).Select(r => r.AssetId).Distinct().Count() }),
            worst = drifted.OrderByDescending(r => r.Rule.Severity).Take(200).Select(DriftDto),
        });
    }
}
