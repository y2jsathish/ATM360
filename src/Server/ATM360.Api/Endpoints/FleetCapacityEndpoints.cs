using Atm360.Api.Security;
using Atm360.AssetManagement;
using Atm360.CapacityPlanning;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

public sealed record SaveRefreshPlanBody(string BankCode, int Year, int Quarter, int Units, string? Note, long ExpectedRevision);

/// <summary>
/// Phase 18K/18L: fleet health roll-ups and capacity planning. Mapped only when <c>FleetManagement:Capacity:Enabled</c> is true. Writes need Administrator.
/// Health reads the status the Status Projection already stored and joins it to the asset repository. Nothing here contacts a terminal or recomputes live status.
/// </summary>
public static class FleetCapacityEndpoints
{
    public static void MapFleetCapacityEndpoints(this IEndpointRouteBuilder api)
    {
        var h = api.MapGroup("/fleet/health").WithTags("Fleet health");
        h.MapGet("/", Report).WithName("GetFleetHealth");
        h.MapGet("/snapshots", Snapshots).RequireAuthorization(Policies.Supervisor).WithName("ListFleetHealthSnapshots");
        h.MapPost("/snapshots", TakeSnapshots).RequireAuthorization(Policies.FleetAdministrator).WithName("TakeFleetHealthSnapshots");

        var c = api.MapGroup("/fleet/capacity").WithTags("Fleet capacity planning");
        c.MapGet("/growth", Growth).RequireAuthorization(Policies.Supervisor).WithName("GetFleetGrowthForecast");
        c.MapGet("/refresh", Refresh).RequireAuthorization(Policies.Supervisor).WithName("GetFleetRefreshForecast");
        c.MapGet("/plans", async (HttpContext ctx, CapacityService s, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null) =>
            TypedResults.Ok((await s.PlansAsync(bank, FleetEndpoints.Scope(ctx, o.Value.Auth), ct)).Select(ToDto))).WithName("ListFleetRefreshPlans");
        c.MapPost("/plans", async (SaveRefreshPlanBody b, HttpContext ctx, CapacityService s, IOptions<ApiOptions> o, CancellationToken ct) =>
        {
            var r = await s.SavePlanAsync(null, b.BankCode ?? string.Empty, b.Year, b.Quarter, b.Units, b.Note, 0, ctx.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(ctx, o.Value.Auth), ct);
            return r.Ok ? TypedResults.Created($"/api/v1/fleet/capacity/plans/{r.Value!.Id}", ToDto(r.Value)) : Reply(r, ToDto);
        }).RequireAuthorization(Policies.FleetAdministrator).WithName("CreateFleetRefreshPlan");
        c.MapPut("/plans/{id:guid}", async (Guid id, SaveRefreshPlanBody b, HttpContext ctx, CapacityService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.SavePlanAsync(id, b.BankCode ?? string.Empty, b.Year, b.Quarter, b.Units, b.Note, b.ExpectedRevision, ctx.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(ctx, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("UpdateFleetRefreshPlan");
    }

    private static object ToDto(HealthCounts k) => new { k.Assets, k.InService, k.Degraded, k.OutOfService, k.Disconnected, k.Silent, k.Maintenance, k.Unknown, k.NoStatus, k.Unlinked, k.Availability };

    private static object ToDto(HealthGroup g) => new { g.Key, counts = ToDto(g.Counts) };

    private static object ToDto(HealthSnapshot s) => new { s.Id, seq = s.Seq, s.AtUtc, s.BankCode, s.Truncated, counts = ToDto(s.Counts), s.TakenBy };

    private static object ToDto(RefreshPlan p) => new { p.Id, p.BankCode, p.Year, p.Quarter, p.Units, p.Note, p.UpdatedBy, p.UpdatedUtc, revision = p.Revision };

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

    private static async Task<IResult> Report(HttpContext h, FleetHealthService s, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, string? region = null, string? vendor = null)
    {
        FleetVendor? fv = null;
        if (!string.IsNullOrWhiteSpace(vendor))
        {
            if (!Enum.TryParse<FleetVendor>(vendor, true, out var v) || !Enum.IsDefined(v))
            {
                return ReadEndpoints.Problem(400, "Unknown vendor.");
            }

            fv = v;
        }

        var r = await s.ReportAsync(FleetEndpoints.Scope(h, o.Value.Auth), bank, region, fv, ct);
        return TypedResults.Ok(new
        {
            r.AtUtc, r.Truncated, total = ToDto(r.Total), byBank = r.ByBank.Select(ToDto), byRegion = r.ByRegion.Select(ToDto), byVendor = r.ByVendor.Select(ToDto),
            longestOutages = r.LongestOutages.Select(x => new { x.AssetId, x.TerminalId, x.BankCode, x.RegionCode, state = x.Class.ToString(), x.SinceUtc, x.Hours }),
        });
    }

    private static async Task<IResult> Snapshots(HttpContext h, FleetHealthService s, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, int limit = 50) =>
        TypedResults.Ok((await s.SnapshotsAsync(bank, limit, FleetEndpoints.Scope(h, o.Value.Auth), ct)).Select(ToDto));

    private static async Task<IResult> TakeSnapshots(HttpContext h, FleetHealthService s, IOptions<ApiOptions> o, CancellationToken ct) =>
        TypedResults.Ok((await s.TakeSnapshotsAsync(h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct)).Select(ToDto));

    private static async Task<IResult> Growth(HttpContext h, CapacityService s, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, int? months = null)
    {
        var g = await s.GrowthAsync(FleetEndpoints.Scope(h, o.Value.Auth), bank, months, ct);
        return TypedResults.Ok(new
        {
            g.CurrentAssets, g.AverageAddedPerMonth, g.AverageRemovedPerMonth,
            history = g.History.Select(x => new { x.Month, x.Added, x.Removed }),
            projection = g.Projection.Select(x => new { x.Month, x.ExpectedAssets }),
        });
    }

    private static async Task<IResult> Refresh(HttpContext h, CapacityService s, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null)
    {
        var f = await s.RefreshAsync(FleetEndpoints.Scope(h, o.Value.Auth), bank, ct);
        return TypedResults.Ok(new
        {
            f.AtUtc, f.RefreshAgeYears, f.LiveAssets, f.Overdue,
            rows = f.Rows.Select(x => new { x.Period, x.BankCode, x.Due, x.DueByAge, x.DueByEndOfSupport, x.Planned, x.Gap }),
        });
    }
}
