using Atm360.Api.Security;
using Atm360.AssetManagement;
using Atm360.Compliance;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

public sealed record RequestExceptionBody(string ControlId, Guid AssetId, string Reason, DateTimeOffset ExpiresUtc);

public sealed record DecideExceptionBody(bool Approve, string? Note, long ExpectedRevision);

public sealed record SaveVendorProfileBody(string DisplayName, string? SupportContact, string? SupportPhone, string? SupportUrl, string? EscalationNote, long ExpectedRevision);

public sealed record SaveModelBody(string Vendor, string ModelPattern, DateTimeOffset? EndOfSaleUtc, DateTimeOffset? EndOfSupportUtc, string? Notes, long ExpectedRevision);

public sealed record AddContractBody(string Vendor, string BankCode, string ContractRef, string? Description, DateTimeOffset StartUtc, DateTimeOffset EndUtc);

/// <summary>
/// Phase 18J/18M: compliance controls, exceptions and snapshots, and vendor management. Mapped only when <c>FleetManagement:Compliance:Enabled</c> is true. Writes need Administrator.
/// Everything is computed from fleet records. Nothing here reads from or sends anything to a terminal. An exception is approved by someone other than its requester, and hides a failure from the score only until it expires.
/// </summary>
public static class FleetComplianceEndpoints
{
    public static void MapFleetComplianceEndpoints(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/fleet/compliance").WithTags("Fleet compliance");
        g.MapGet("/controls", () => TypedResults.Ok(ComplianceEngine.Controls.Select(c => new { c.Id, c.Title, severity = c.Severity.ToString(), c.Description }))).WithName("ListFleetComplianceControls");
        g.MapGet("/report", Report).RequireAuthorization(Policies.Supervisor).WithName("GetFleetComplianceReport");
        g.MapGet("/assets/{id:guid}", AssetFindings).WithName("GetFleetAssetCompliance");
        g.MapGet("/snapshots", Snapshots).RequireAuthorization(Policies.Supervisor).WithName("ListFleetComplianceSnapshots");
        g.MapPost("/snapshots", TakeSnapshots).RequireAuthorization(Policies.FleetAdministrator).WithName("TakeFleetComplianceSnapshots");
        g.MapGet("/exceptions", ListExceptions).WithName("ListFleetComplianceExceptions");
        g.MapGet("/exceptions/{id:guid}", async (Guid id, HttpContext h, ComplianceService s, IOptions<ApiOptions> o, CancellationToken ct) => Reply(await s.GetExceptionAsync(id, FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).WithName("GetFleetComplianceException");
        g.MapPost("/exceptions", async (RequestExceptionBody b, HttpContext h, ComplianceService s, IOptions<ApiOptions> o, CancellationToken ct) =>
        {
            var r = await s.RequestExceptionAsync(b.ControlId ?? string.Empty, b.AssetId, b.Reason ?? string.Empty, b.ExpiresUtc, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct);
            return r.Ok ? TypedResults.Created($"/api/v1/fleet/compliance/exceptions/{r.Value!.Id}", ToDto(r.Value)) : Reply(r, ToDto);
        }).RequireAuthorization(Policies.FleetAdministrator).WithName("RequestFleetComplianceException");
        g.MapPost("/exceptions/{id:guid}/decide", async (Guid id, DecideExceptionBody b, HttpContext h, ComplianceService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.DecideExceptionAsync(id, b.Approve, b.Note, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("DecideFleetComplianceException");
        g.MapPost("/exceptions/{id:guid}/revoke", async (Guid id, ReasonBody b, HttpContext h, ComplianceService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.RevokeExceptionAsync(id, b.Reason ?? string.Empty, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("RevokeFleetComplianceException");

        var v = api.MapGroup("/fleet/vendors").WithTags("Fleet vendor management");
        v.MapGet("/", async (VendorService s, CancellationToken ct) => TypedResults.Ok((await s.ProfilesAsync(ct)).Select(ToDto))).WithName("ListFleetVendors");
        v.MapPut("/{vendor}", SaveProfile).RequireAuthorization(Policies.FleetAdministrator).WithName("SaveFleetVendorProfile");
        v.MapGet("/report", VendorReport).RequireAuthorization(Policies.Supervisor).WithName("GetFleetVendorReport");
        v.MapGet("/models", async (VendorService s, CancellationToken ct, string? vendor = null) =>
        {
            if (!TryVendor(vendor, out var fv))
            {
                return ReadEndpoints.Problem(400, "Unknown vendor.");
            }

            return TypedResults.Ok((await s.ModelsAsync(fv, ct)).Select(ToDto));
        }).WithName("ListFleetVendorModels");
        v.MapPost("/models", CreateModel).RequireAuthorization(Policies.FleetAdministrator).WithName("CreateFleetVendorModel");
        v.MapPut("/models/{id:guid}", UpdateModel).RequireAuthorization(Policies.FleetAdministrator).WithName("UpdateFleetVendorModel");
        v.MapGet("/contracts", async (HttpContext h, VendorService s, IOptions<ApiOptions> o, CancellationToken ct, string? vendor = null, string? bank = null) =>
        {
            if (!TryVendor(vendor, out var fv))
            {
                return ReadEndpoints.Problem(400, "Unknown vendor.");
            }

            return TypedResults.Ok((await s.ContractsAsync(fv, bank, FleetEndpoints.Scope(h, o.Value.Auth), ct)).Select(c => ToDto(c, DateTimeOffset.UtcNow)));
        }).WithName("ListFleetSupportContracts");
        v.MapPost("/contracts", AddContract).RequireAuthorization(Policies.FleetAdministrator).WithName("AddFleetSupportContract");
        v.MapPost("/contracts/{id:guid}/cancel", async (Guid id, RevisionBody b, HttpContext h, VendorService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.CancelContractAsync(id, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), c => ToDto(c, DateTimeOffset.UtcNow))).RequireAuthorization(Policies.FleetAdministrator).WithName("CancelFleetSupportContract");
    }

    private static object ToDto(Finding f) => new { f.AssetId, f.ControlId, severity = f.Severity.ToString(), f.Detail };

    private static object ToDto(ComplianceSnapshot s) => new
    {
        s.Id, s.AtUtc, s.BankCode, s.AssetsChecked, s.Truncated, s.Score, s.TakenBy, seq = s.Seq,
        controls = s.Controls.Select(c => new { c.ControlId, c.Passed, c.Failed, c.Waived, c.Assessed }),
    };

    private static object ToDto(ComplianceException e) => new
    {
        e.Id, e.ControlId, e.AssetId, e.BankCode, e.RegionCode, vendor = e.Vendor?.ToString(), e.Reason, e.ExpiresUtc, state = e.State.ToString(), e.RequestedBy, e.CreatedUtc, e.DecidedBy, e.DecidedUtc, e.DecisionNote, revision = e.Revision,
    };

    private static object ToDto(VendorProfile p) => new { vendor = p.Vendor.ToString(), p.DisplayName, p.SupportContact, p.SupportPhone, p.SupportUrl, p.EscalationNote, p.UpdatedBy, p.UpdatedUtc, revision = p.Revision };

    private static object ToDto(ModelLifecycle m) => new { m.Id, vendor = m.Vendor.ToString(), m.ModelPattern, m.EndOfSaleUtc, m.EndOfSupportUtc, m.Notes, m.UpdatedBy, m.UpdatedUtc, revision = m.Revision };

    private static object ToDto(SupportContract c, DateTimeOffset now) => new
    {
        c.Id, vendor = c.Vendor.ToString(), c.BankCode, c.ContractRef, c.Description, c.StartUtc, c.EndUtc, c.CreatedBy, c.CreatedUtc, c.CancelledBy, c.CancelledUtc, active = c.IsActive(now), revision = c.Revision,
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

    private static bool TryVendor(string? name, out FleetVendor? vendor)
    {
        vendor = null;
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }

        if (!Enum.TryParse<FleetVendor>(name, true, out var v) || !Enum.IsDefined(v))
        {
            return false;
        }

        vendor = v;
        return true;
    }

    private static async Task<IResult> Report(HttpContext h, ComplianceService s, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, string? region = null, string? vendor = null, int? take = null)
    {
        if (!TryVendor(vendor, out var fv))
        {
            return ReadEndpoints.Problem(400, "Unknown vendor.");
        }

        var r = await s.EvaluateAsync(FleetEndpoints.Scope(h, o.Value.Auth), bank, region, fv, take, ct);
        return TypedResults.Ok(new
        {
            r.AtUtc, r.AssetsChecked, r.Truncated, r.Score,
            controls = r.Controls.Select(c => new { c.Control.Id, c.Control.Title, severity = c.Control.Severity.ToString(), c.Assessed, c.Passed, c.Failed, c.Waived }),
            scoreByBank = r.ScoreByBank,
            findings = r.Findings.Select(ToDto),
        });
    }

    private static async Task<IResult> AssetFindings(Guid id, HttpContext h, ComplianceService s, IOptions<ApiOptions> o, CancellationToken ct)
    {
        var r = await s.AssetAsync(id, FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return r.Ok ? TypedResults.Ok(new { findings = r.Value.Findings.Select(ToDto), waived = r.Value.Waived.Select(ToDto) }) : ReadEndpoints.NotFound();
    }

    private static async Task<IResult> Snapshots(HttpContext h, ComplianceService s, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, int limit = 50) =>
        TypedResults.Ok((await s.SnapshotsAsync(bank, limit, FleetEndpoints.Scope(h, o.Value.Auth), ct)).Select(ToDto));

    private static async Task<IResult> TakeSnapshots(HttpContext h, ComplianceService s, IOptions<ApiOptions> o, CancellationToken ct) =>
        TypedResults.Ok((await s.TakeSnapshotsAsync(h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct)).Select(ToDto));

    private static async Task<IResult> ListExceptions(HttpContext h, ComplianceService s, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, string? state = null, Guid? asset = null, long after = 0, int pageSize = 100)
    {
        ExceptionState? st = null;
        if (state is not null)
        {
            if (!Enum.TryParse<ExceptionState>(state, true, out var sv) || !Enum.IsDefined(sv))
            {
                return ReadEndpoints.Problem(400, "Unknown state.");
            }

            st = sv;
        }

        var (items, next) = await s.ExceptionsAsync(new ExceptionQuery { BankCode = bank, State = st, AssetId = asset, AfterSeq = after, PageSize = pageSize }, FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return TypedResults.Ok(new { items = items.Select(ToDto), nextAfter = next });
    }

    private static async Task<IResult> SaveProfile(string vendor, SaveVendorProfileBody b, HttpContext h, VendorService s, IOptions<ApiOptions> o, CancellationToken ct)
    {
        if (!Enum.TryParse<FleetVendor>(vendor, true, out var fv) || !Enum.IsDefined(fv))
        {
            return ReadEndpoints.Problem(400, "Unknown vendor.");
        }

        return Reply(await s.SaveProfileAsync(fv, b.DisplayName ?? string.Empty, b.SupportContact, b.SupportPhone, b.SupportUrl, b.EscalationNote, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto);
    }

    private static async Task<IResult> CreateModel(SaveModelBody b, HttpContext h, VendorService s, IOptions<ApiOptions> o, CancellationToken ct)
    {
        if (!Enum.TryParse<FleetVendor>(b.Vendor, true, out var fv) || !Enum.IsDefined(fv))
        {
            return ReadEndpoints.Problem(400, "Unknown vendor.");
        }

        var r = await s.SaveModelAsync(null, fv, b.ModelPattern ?? string.Empty, b.EndOfSaleUtc, b.EndOfSupportUtc, b.Notes, 0, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return r.Ok ? TypedResults.Created($"/api/v1/fleet/vendors/models/{r.Value!.Id}", ToDto(r.Value)) : Reply(r, ToDto);
    }

    private static async Task<IResult> UpdateModel(Guid id, SaveModelBody b, HttpContext h, VendorService s, IOptions<ApiOptions> o, CancellationToken ct)
    {
        if (!Enum.TryParse<FleetVendor>(b.Vendor, true, out var fv) || !Enum.IsDefined(fv))
        {
            return ReadEndpoints.Problem(400, "Unknown vendor.");
        }

        return Reply(await s.SaveModelAsync(id, fv, b.ModelPattern ?? string.Empty, b.EndOfSaleUtc, b.EndOfSupportUtc, b.Notes, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto);
    }

    private static async Task<IResult> AddContract(AddContractBody b, HttpContext h, VendorService s, IOptions<ApiOptions> o, CancellationToken ct)
    {
        if (!Enum.TryParse<FleetVendor>(b.Vendor, true, out var fv) || !Enum.IsDefined(fv))
        {
            return ReadEndpoints.Problem(400, "Unknown vendor.");
        }

        var r = await s.AddContractAsync(fv, b.BankCode ?? string.Empty, b.ContractRef ?? string.Empty, b.Description, b.StartUtc, b.EndUtc, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return r.Ok ? TypedResults.Created($"/api/v1/fleet/vendors/contracts/{r.Value!.Id}", ToDto(r.Value, DateTimeOffset.UtcNow)) : Reply(r, c => ToDto(c, DateTimeOffset.UtcNow));
    }

    private static async Task<IResult> VendorReport(HttpContext h, AssetService assets, VendorService s, ComplianceOptions options, IOptions<ApiOptions> o, CancellationToken ct)
    {
        var scope = FleetEndpoints.Scope(h, o.Value.Auth);
        var list = new List<Asset>();
        long after = 0;
        while (list.Count < options.MaxAssets)
        {
            var page = (await assets.ListAsync(new AssetQuery { AfterSeq = after, PageSize = 500 }, scope, ct)).Value!;
            list.AddRange(page.Items);
            if (page.NextAfterSeq is not { } n)
            {
                break;
            }

            after = n;
        }

        var summary = await s.SummaryAsync(list, scope, ct);
        return TypedResults.Ok(summary.Select(x => new
        {
            vendor = x.Vendor.ToString(), x.DisplayName, x.Assets, x.Supported, x.EndOfSale, x.EndOfSupport, x.Unknown, x.ActiveContracts, x.ContractsExpiringSoon,
            models = x.Models.Select(m => new { m.Model, m.Assets, support = m.Support.ToString() }),
        }));
    }
}
