using Atm360.Api.Security;
using Atm360.AssetManagement;
using Atm360.Provisioning;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

public sealed record CreateChangeBody(string Title, string? Description, string Type, string Risk, string BankCode, string? RegionCode, string? Vendor, DateTimeOffset PlannedStartUtc, DateTimeOffset PlannedEndUtc);

public sealed record DecideChangeBody(bool Approve, string? Note, long ExpectedRevision);

public sealed record CloseChangeBody(bool Success, string Note, long ExpectedRevision);

public sealed record ReasonBody(string Reason, long ExpectedRevision);

public sealed record CreateFreezeBody(string Name, string? BankCode, string? RegionCode, DateTimeOffset StartUtc, DateTimeOffset EndUtc, string Reason);

public sealed record ReleaseItemBody(string Kind, string Reference, string? Description);

public sealed record ReleaseRingBody(string Name, int SoakHours);

public sealed record CreateReleaseBody(string Name, string Version, string? Description, string BankCode, string? RegionCode, string? Vendor, Guid ChangeId, List<ReleaseItemBody> Items, List<ReleaseRingBody> Rings);

public sealed record RingNoteBody(string? Note, long ExpectedRevision);

/// <summary>
/// Phase 18I/18N: change requests, freeze windows and release plans. Mapped only when <c>FleetManagement:Provisioning:Enabled</c> is true. Writes need Administrator.
/// Decisions and approvals take the person from the authenticated token and refuse the requester or creator. These endpoints record plans and confirmations. They do not install anything on a terminal.
/// </summary>
public static class FleetChangeEndpoints
{
    public static void MapFleetChangeEndpoints(this IEndpointRouteBuilder api)
    {
        var changes = api.MapGroup("/fleet/changes").WithTags("Fleet change management");
        changes.MapGet("/", ListChanges).WithName("ListFleetChanges");
        changes.MapGet("/{id:guid}", async (Guid id, HttpContext h, ChangeService s, IOptions<ApiOptions> o, CancellationToken ct) => Reply(await s.GetAsync(id, FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).WithName("GetFleetChange");
        changes.MapGet("/{id:guid}/events", async (Guid id, HttpContext h, ChangeService s, IOptions<ApiOptions> o, CancellationToken ct) => Reply(await s.EventsAsync(id, FleetEndpoints.Scope(h, o.Value.Auth), ct), Events)).WithName("ListFleetChangeEvents");
        changes.MapPost("/", CreateChange).RequireAuthorization(Policies.FleetAdministrator).WithName("CreateFleetChange");
        changes.MapPost("/{id:guid}/submit", async (Guid id, RevisionBody b, HttpContext h, ChangeService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.SubmitAsync(id, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("SubmitFleetChange");
        changes.MapPost("/{id:guid}/decide", async (Guid id, DecideChangeBody b, HttpContext h, ChangeService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.DecideAsync(id, b.Approve, b.Note, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("DecideFleetChange");
        changes.MapPost("/{id:guid}/close", async (Guid id, CloseChangeBody b, HttpContext h, ChangeService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.CloseAsync(id, b.Success, b.Note ?? string.Empty, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("CloseFleetChange");
        changes.MapPost("/{id:guid}/cancel", async (Guid id, ReasonBody b, HttpContext h, ChangeService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.CancelAsync(id, b.Reason ?? string.Empty, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("CancelFleetChange");

        var freezes = api.MapGroup("/fleet/freezes").WithTags("Fleet change management");
        freezes.MapGet("/", async (HttpContext h, ChangeService s, IOptions<ApiOptions> o, CancellationToken ct) => TypedResults.Ok((await s.FreezesAsync(FleetEndpoints.Scope(h, o.Value.Auth), ct)).Select(ToDto))).WithName("ListFleetFreezes");
        freezes.MapPost("/", async (CreateFreezeBody b, HttpContext h, ChangeService s, IOptions<ApiOptions> o, CancellationToken ct) =>
        {
            var r = await s.CreateFreezeAsync(b.Name ?? string.Empty, b.BankCode, b.RegionCode, b.StartUtc, b.EndUtc, b.Reason ?? string.Empty, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct);
            return r.Ok ? TypedResults.Created($"/api/v1/fleet/freezes/{r.Value!.Id}", ToDto(r.Value)) : Reply(r, ToDto);
        }).RequireAuthorization(Policies.FleetAdministrator).WithName("CreateFleetFreeze");
        freezes.MapPost("/{id:guid}/cancel", async (Guid id, RevisionBody b, HttpContext h, ChangeService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.CancelFreezeAsync(id, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("CancelFleetFreeze");

        var releases = api.MapGroup("/fleet/releases").WithTags("Fleet release management");
        releases.MapGet("/", ListReleases).WithName("ListFleetReleases");
        releases.MapGet("/{id:guid}", async (Guid id, HttpContext h, ReleaseService s, IOptions<ApiOptions> o, CancellationToken ct) => Reply(await s.GetAsync(id, FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).WithName("GetFleetRelease");
        releases.MapGet("/{id:guid}/events", async (Guid id, HttpContext h, ReleaseService s, IOptions<ApiOptions> o, CancellationToken ct) => Reply(await s.EventsAsync(id, FleetEndpoints.Scope(h, o.Value.Auth), ct), Events)).WithName("ListFleetReleaseEvents");
        releases.MapPost("/", CreateRelease).RequireAuthorization(Policies.FleetAdministrator).WithName("CreateFleetRelease");
        releases.MapPost("/{id:guid}/approve", async (Guid id, RevisionBody b, HttpContext h, ReleaseService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.ApproveAsync(id, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("ApproveFleetRelease");
        releases.MapPost("/{id:guid}/rings/{no:int}/start", async (Guid id, int no, RevisionBody b, HttpContext h, ReleaseService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.StartRingAsync(id, no, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("StartFleetReleaseRing");
        releases.MapPost("/{id:guid}/rings/{no:int}/complete", async (Guid id, int no, RingNoteBody b, HttpContext h, ReleaseService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.CompleteRingAsync(id, no, b.Note, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("CompleteFleetReleaseRing");
        releases.MapPost("/{id:guid}/rings/{no:int}/fail", async (Guid id, int no, RingNoteBody b, HttpContext h, ReleaseService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.FailRingAsync(id, no, b.Note ?? string.Empty, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("FailFleetReleaseRing");
        releases.MapPost("/{id:guid}/cancel", async (Guid id, ReasonBody b, HttpContext h, ReleaseService s, IOptions<ApiOptions> o, CancellationToken ct) =>
            Reply(await s.CancelAsync(id, b.Reason ?? string.Empty, b.ExpectedRevision, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto)).RequireAuthorization(Policies.FleetAdministrator).WithName("CancelFleetRelease");
    }

    private static object Events(IReadOnlyList<RecordEvent> e) => e.Select(x => new { x.AtUtc, x.Actor, x.Action, x.Detail });

    private static object ToDto(ChangeRequest c) => new
    {
        c.Id, c.Reference, c.Title, c.Description, type = c.Type.ToString(), risk = c.Risk.ToString(), c.BankCode, c.RegionCode, vendor = c.Vendor?.ToString(), c.PlannedStartUtc, c.PlannedEndUtc,
        state = c.State.ToString(), c.RequestedBy, c.CreatedUtc, c.SubmittedUtc, c.DecidedBy, c.DecidedUtc, c.DecisionNote, c.OverridesFreeze, c.ClosedBy, c.ClosedUtc, c.CloseNote, revision = c.Revision,
    };

    private static object ToDto(FreezeWindow w) => new { w.Id, w.Name, w.BankCode, w.RegionCode, w.StartUtc, w.EndUtc, w.Reason, w.CreatedBy, w.CreatedUtc, w.CancelledBy, w.CancelledUtc, revision = w.Revision };

    private static object ToDto(Release r) => new
    {
        r.Id, r.Name, r.Version, r.Description, r.BankCode, r.RegionCode, vendor = r.Vendor?.ToString(), r.ChangeId, state = r.State.ToString(), r.CreatedBy, r.CreatedUtc, r.ApprovedBy, r.ApprovedUtc, r.CloseNote,
        items = r.Items.Select(i => new { kind = i.Kind.ToString(), i.Reference, i.Description }),
        rings = r.Rings.Select(g => new { no = g.No, g.Name, g.SoakHours, state = g.State.ToString(), g.StartedBy, g.StartedUtc, g.DoneUtc, g.Note }),
        revision = r.Revision,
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

    private static async Task<IResult> ListChanges(HttpContext h, ChangeService svc, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, string? region = null, string? state = null, string? type = null, long after = 0, int pageSize = 100)
    {
        ChangeState? s = null;
        ChangeType? t = null;
        if (state is not null)
        {
            if (!Enum.TryParse<ChangeState>(state, true, out var sv) || !Enum.IsDefined(sv)) { return ReadEndpoints.Problem(400, "Unknown state."); }
            s = sv;
        }

        if (type is not null)
        {
            if (!Enum.TryParse<ChangeType>(type, true, out var tv) || !Enum.IsDefined(tv)) { return ReadEndpoints.Problem(400, "Unknown type."); }
            t = tv;
        }

        var (items, next) = await svc.ListAsync(new ChangeQuery { BankCode = bank, RegionCode = region, State = s, Type = t, AfterSeq = after, PageSize = pageSize }, FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return TypedResults.Ok(new { items = items.Select(ToDto), nextAfter = next });
    }

    private static async Task<IResult> CreateChange(CreateChangeBody b, HttpContext h, ChangeService svc, IOptions<ApiOptions> o, CancellationToken ct)
    {
        if (!Enum.TryParse<ChangeType>(b.Type, true, out var type) || !Enum.IsDefined(type) || !Enum.TryParse<ChangeRisk>(b.Risk, true, out var risk) || !Enum.IsDefined(risk) || !TryVendor(b.Vendor, out var vendor))
        {
            return ReadEndpoints.Problem(400, "Unknown type, risk or vendor.");
        }

        var r = await svc.CreateAsync(new NewChange(b.Title ?? string.Empty, b.Description, type, risk, b.BankCode ?? string.Empty, b.RegionCode, vendor, b.PlannedStartUtc, b.PlannedEndUtc), h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return r.Ok ? TypedResults.Created($"/api/v1/fleet/changes/{r.Value!.Id}", ToDto(r.Value)) : Reply(r, ToDto);
    }

    private static async Task<IResult> ListReleases(HttpContext h, ReleaseService svc, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, string? region = null, string? state = null, long after = 0, int pageSize = 100)
    {
        ReleaseState? s = null;
        if (state is not null)
        {
            if (!Enum.TryParse<ReleaseState>(state, true, out var sv) || !Enum.IsDefined(sv)) { return ReadEndpoints.Problem(400, "Unknown state."); }
            s = sv;
        }

        var (items, next) = await svc.ListAsync(new ReleaseQuery { BankCode = bank, RegionCode = region, State = s, AfterSeq = after, PageSize = pageSize }, FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return TypedResults.Ok(new { items = items.Select(ToDto), nextAfter = next });
    }

    private static async Task<IResult> CreateRelease(CreateReleaseBody b, HttpContext h, ReleaseService svc, IOptions<ApiOptions> o, CancellationToken ct)
    {
        var items = new List<ReleaseItem>();
        foreach (var i in b.Items ?? [])
        {
            if (!Enum.TryParse<ReleaseItemKind>(i.Kind, true, out var kind) || !Enum.IsDefined(kind))
            {
                return ReadEndpoints.Problem(400, "An item has an unknown kind.");
            }

            items.Add(new ReleaseItem(kind, i.Reference ?? string.Empty, i.Description ?? string.Empty));
        }

        if (!TryVendor(b.Vendor, out var vendor))
        {
            return ReadEndpoints.Problem(400, "Unknown vendor.");
        }

        var rings = (b.Rings ?? []).Select(g => new ReleaseRing(0, g.Name ?? string.Empty, g.SoakHours)).ToList();
        var r = await svc.CreateAsync(new NewRelease(b.Name ?? string.Empty, b.Version ?? string.Empty, b.Description, b.BankCode ?? string.Empty, b.RegionCode, vendor, b.ChangeId, items, rings), h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return r.Ok ? TypedResults.Created($"/api/v1/fleet/releases/{r.Value!.Id}", ToDto(r.Value)) : Reply(r, ToDto);
    }
}
