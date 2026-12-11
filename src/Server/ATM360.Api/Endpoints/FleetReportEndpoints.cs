using Atm360.Api.Security;
using Atm360.AssetManagement;
using Atm360.FleetReporting;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

public sealed record RunReportBody(string? Bank, string? Region, string? Vendor, string? Format);

public sealed record CreateReportScheduleBody(string ReportId, string Name, string? Bank, string? Region, string? Vendor, string? Format, int EveryHours);

/// <summary>
/// Phase 18O: enterprise reporting. Mapped only when <c>FleetManagement:Reporting:Enabled</c> is true. Running a report needs Supervisor, schedules need Administrator.
/// A report shows only what the caller's scope allows, and a schedule can never read more than its creator could. Nothing is emailed or pushed anywhere: output is fetched here.
/// </summary>
public static class FleetReportEndpoints
{
    public static void MapFleetReportEndpoints(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/fleet/reports").WithTags("Fleet reporting");
        g.MapGet("/", (ReportService s) => TypedResults.Ok(s.Catalogue().Select(d => new { d.Id, d.Title, d.Description, d.Filters }))).WithName("ListFleetReports");
        g.MapPost("/{id}/run", Run).RequireAuthorization(Policies.Supervisor).WithName("RunFleetReport");
        g.MapGet("/schedules", Schedules).RequireAuthorization(Policies.Supervisor).WithName("ListFleetReportSchedules");
        g.MapPost("/schedules", CreateSchedule).RequireAuthorization(Policies.FleetAdministrator).WithName("CreateFleetReportSchedule");
        g.MapPost("/schedules/{id:guid}/enable", async (Guid id, RevisionBody b, HttpContext h, ReportService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.SetEnabledAsync(id, true, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("EnableFleetReportSchedule");
        g.MapPost("/schedules/{id:guid}/disable", async (Guid id, RevisionBody b, HttpContext h, ReportService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.SetEnabledAsync(id, false, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("DisableFleetReportSchedule");
        g.MapGet("/runs", Runs).RequireAuthorization(Policies.Supervisor).WithName("ListFleetReportRuns");
        g.MapGet("/runs/{id:guid}/content", RunContent).RequireAuthorization(Policies.Supervisor).WithName("GetFleetReportRunContent");
    }

    private static object ToDto(ReportSchedule s) => new
    {
        s.Id, s.ReportId, s.Name, bank = s.BankCode, region = s.RegionCode, vendor = s.Vendor?.ToString(), format = s.Format.ToString(), s.EveryHours, s.Enabled, s.NextDueUtc, s.LastRunUtc, s.CreatedBy, s.CreatedUtc, revision = s.Revision,
    };

    private static object ToDto(ReportRun r) => new
    {
        r.Id, seq = r.Seq, r.ScheduleId, r.ReportId, bank = r.BankCode, format = r.Format.ToString(), r.AtUtc, r.RequestedBy, r.Rows, r.Chars, r.Truncated, status = r.Status.ToString(), r.Error, hasContent = r.Content is not null,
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

    private static bool TryFormat(string? name, out ReportFormat format)
    {
        format = ReportFormat.Csv;
        return string.IsNullOrWhiteSpace(name) || (Enum.TryParse(name, true, out format) && Enum.IsDefined(format));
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

    private static async Task<IResult> Run(string id, RunReportBody? b, HttpContext h, ReportService s, IOptions<ApiOptions> o, CancellationToken ct, string? format = null)
    {
        if (!TryFormat(b?.Format ?? format, out var f) || !TryVendor(b?.Vendor, out var vendor))
        {
            return ReadEndpoints.Problem(400, "Unknown format or vendor.");
        }

        var r = await s.RunAsync(new Atm360.FleetReporting.ReportRequest(id, b?.Bank, b?.Region, vendor), f, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct);
        if (!r.Ok)
        {
            return Reply(r, x => x);
        }

        return TypedResults.Text(ReportRenderer.Render(r.Value!, f), ReportRenderer.ContentType(f));
    }

    private static async Task<IResult> Schedules(HttpContext h, ReportService s, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, long after = 0, int pageSize = 100)
    {
        var (items, next) = await s.SchedulesAsync(new ScheduleQuery(bank, null, after, pageSize), FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return TypedResults.Ok(new { items = items.Select(ToDto), nextAfter = next });
    }

    private static async Task<IResult> CreateSchedule(CreateReportScheduleBody b, HttpContext h, ReportService s, IOptions<ApiOptions> o, CancellationToken ct)
    {
        if (!TryFormat(b.Format, out var f) || !TryVendor(b.Vendor, out var vendor))
        {
            return ReadEndpoints.Problem(400, "Unknown format or vendor.");
        }

        var r = await s.CreateScheduleAsync(b.ReportId ?? string.Empty, b.Name ?? string.Empty, b.Bank, b.Region, vendor, f, b.EveryHours, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return r.Ok ? TypedResults.Created($"/api/v1/fleet/reports/schedules/{r.Value!.Id}", ToDto(r.Value)) : Reply(r, ToDto);
    }

    private static async Task<IResult> Runs(HttpContext h, ReportService s, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, Guid? schedule = null, long after = 0, int pageSize = 100)
    {
        var (items, next) = await s.RunsAsync(new RunQuery(bank, schedule, after, pageSize), FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return TypedResults.Ok(new { items = items.Select(ToDto), nextAfter = next });
    }

    private static async Task<IResult> RunContent(Guid id, HttpContext h, ReportService s, IOptions<ApiOptions> o, CancellationToken ct)
    {
        var r = await s.RunContentAsync(id, FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return r.Ok ? TypedResults.Text(r.Value!.Content!, ReportRenderer.ContentType(r.Value.Format)) : Reply(r, ToDto);
    }
}
