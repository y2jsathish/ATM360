using Atm360.Api.Security;
using Atm360.AssetManagement;
using Atm360.Provisioning;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

public sealed record OpenCaseBody(string Kind, Guid AssetId, string Reason);

public sealed record StepBody(string? Note, long ExpectedRevision);

public sealed record CancelCaseBody(string Reason, long ExpectedRevision);

/// <summary>
/// Phase 18G/18H: provisioning and decommissioning cases. Mapped only when <c>FleetManagement:Provisioning:Enabled</c> is true. Writes need Administrator.
/// Approval, completion and disposal take the person from the authenticated token and refuse the person who opened the case, so a second, authenticated person is always involved.
/// A case moves the asset's recorded state and records people's confirmations. It never contacts a terminal.
/// </summary>
public static class FleetCaseEndpoints
{
    public static void MapFleetCaseEndpoints(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/fleet/cases").WithTags("Fleet provisioning and decommissioning");

        g.MapGet("/", List).WithName("ListFleetCases");
        g.MapGet("/{id:guid}", async (Guid id, HttpContext h, CaseService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.GetAsync(id, FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).WithName("GetFleetCase");
        g.MapGet("/{id:guid}/events", async (Guid id, HttpContext h, CaseService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.EventsAsync(id, FleetEndpoints.Scope(h, o.Value.Auth), ct), e => e.Select(x => new { x.AtUtc, x.Actor, x.Action, x.Detail }))).WithName("ListFleetCaseEvents");

        g.MapPost("/", Open).RequireAuthorization(Policies.FleetAdministrator).WithName("OpenFleetCase");
        g.MapPost("/{id:guid}/steps/{key}", async (Guid id, string key, StepBody b, HttpContext h, CaseService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.CompleteStepAsync(id, key, b.Note, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("CompleteFleetCaseStep");
        g.MapPost("/{id:guid}/approve", async (Guid id, RevisionBody b, HttpContext h, CaseService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.ApproveAsync(id, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("ApproveFleetCase");
        g.MapPost("/{id:guid}/complete", async (Guid id, RevisionBody b, HttpContext h, CaseService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.CompleteAsync(id, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("CompleteFleetCase");
        g.MapPost("/{id:guid}/cancel", async (Guid id, CancelCaseBody b, HttpContext h, CaseService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.CancelAsync(id, b.Reason ?? string.Empty, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("CancelFleetCase");
        g.MapPost("/{id:guid}/dispose", async (Guid id, RevisionBody b, HttpContext h, CaseService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.DisposeAsync(id, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("DisposeFleetCase");
    }

    private static object ToDto(WorkflowCase c) => new
    {
        c.Id, kind = c.Kind.ToString(), c.AssetId, c.BankCode, c.RegionCode, vendor = c.Vendor?.ToString(), c.TerminalId, state = c.State.ToString(), c.Reason, c.OpenedBy, c.OpenedUtc, c.ApprovedBy, c.ApprovedUtc,
        c.CompletedBy, c.CompletedUtc, c.DisposedBy, c.DisposedUtc, c.CancelReason, revision = c.Revision,
        steps = c.Steps.Select(s => new { key = s.Key, title = s.Title, done = s.IsDone, s.DoneBy, s.DoneUtc, s.Note }),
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

    private static async Task<IResult> List(HttpContext h, CaseService svc, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, string? region = null, string? kind = null, string? state = null, Guid? assetId = null, long after = 0, int pageSize = 100)
    {
        CaseKind? k = null;
        CaseState? s = null;
        if (kind is not null)
        {
            if (!Enum.TryParse<CaseKind>(kind, true, out var kv) || !Enum.IsDefined(kv)) { return ReadEndpoints.Problem(400, "Unknown kind."); }
            k = kv;
        }

        if (state is not null)
        {
            if (!Enum.TryParse<CaseState>(state, true, out var sv) || !Enum.IsDefined(sv)) { return ReadEndpoints.Problem(400, "Unknown state."); }
            s = sv;
        }

        var (items, next) = await svc.ListAsync(new CaseQuery { BankCode = bank, RegionCode = region, Kind = k, State = s, AssetId = assetId, AfterSeq = after, PageSize = pageSize }, FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return TypedResults.Ok(new { items = items.Select(ToDto), nextAfter = next });
    }

    private static async Task<IResult> Open(OpenCaseBody b, HttpContext h, CaseService svc, IOptions<ApiOptions> o, CancellationToken ct)
    {
        if (!Enum.TryParse<CaseKind>(b.Kind, true, out var kind) || !Enum.IsDefined(kind))
        {
            return ReadEndpoints.Problem(400, "Kind must be Provisioning or Decommissioning.");
        }

        var r = await svc.OpenAsync(kind, b.AssetId, b.Reason ?? string.Empty, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return r.Ok ? TypedResults.Created($"/api/v1/fleet/cases/{r.Value!.Id}", ToDto(r.Value)) : Reply(r, ToDto);
    }
}
