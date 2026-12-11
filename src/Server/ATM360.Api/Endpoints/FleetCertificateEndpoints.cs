using Atm360.Api.Security;
using Atm360.AssetManagement;
using Atm360.CertificateManagement;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

public sealed record ObserveCertificateBody(string Purpose, string? TerminalId, string? BankCode, string? RegionCode, string Thumbprint, string Subject, string Issuer, string SerialNumber,
    DateTimeOffset NotBeforeUtc, DateTimeOffset NotAfterUtc, string KeyAlgorithm, int KeySizeBits, string? Source);

public sealed record RevokeCertificateBody(string Reason, long ExpectedRevision);

public sealed record OpenRenewalBody(string? Note);

public sealed record MoveRenewalBody(string To, long ExpectedRevision);

/// <summary>
/// Phase 18F: certificate register, expiry and policy reports, renewal tracking. Mapped only when <c>FleetManagement:Certificates:Enabled</c> is true. Writes need Administrator.
/// The register holds public facts and refuses key material. Nothing here issues, installs or removes a certificate, and revoking here does not change the API's own revocation list.
/// </summary>
public static class FleetCertificateEndpoints
{
    public static void MapFleetCertificateEndpoints(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/fleet/certificates").WithTags("Fleet certificates");

        g.MapGet("/", List).WithName("ListFleetCertificates");
        g.MapGet("/{id:guid}", Get).WithName("GetFleetCertificate");
        g.MapGet("/report", Report).RequireAuthorization(Policies.Supervisor).WithName("GetFleetCertificateReport");
        g.MapGet("/renewals-due", RenewalsDue).RequireAuthorization(Policies.Supervisor).WithName("ListFleetCertificateRenewalsDue");
        g.MapGet("/revoked-thumbprints", Revoked).RequireAuthorization(Policies.Supervisor).WithName("ListFleetRevokedThumbprints");
        g.MapGet("/renewals", Renewals).RequireAuthorization(Policies.Supervisor).WithName("ListFleetCertificateRenewals");
        g.MapPost("/", Observe).RequireAuthorization(Policies.FleetAdministrator).WithName("RecordFleetCertificate");
        g.MapPost("/{id:guid}/revoke", Revoke).RequireAuthorization(Policies.FleetAdministrator).WithName("RevokeFleetCertificate");
        g.MapPost("/{id:guid}/renewals", OpenRenewal).RequireAuthorization(Policies.FleetAdministrator).WithName("OpenFleetCertificateRenewal");
        g.MapPost("/renewals/{id:guid}/move", MoveRenewal).RequireAuthorization(Policies.FleetAdministrator).WithName("MoveFleetCertificateRenewal");
    }

    private static object ToDto(CertificateRecord c, CertificateService s)
    {
        var a = s.Assess(c);
        return new
        {
            c.Id, c.BankCode, c.RegionCode, vendor = c.Vendor?.ToString(), c.AssetId, c.TerminalId, purpose = c.Purpose.ToString(), c.Thumbprint, c.Subject, c.Issuer, c.SerialNumber, c.NotBeforeUtc, c.NotAfterUtc,
            c.KeyAlgorithm, c.KeySizeBits, state = c.State.ToString(), c.StateReason, c.FirstSeenUtc, c.LastSeenUtc, c.Source, revision = c.Revision,
            health = a.Health.ToString(), a.DaysToExpiry, healthDetail = a.Detail,
        };
    }

    private static object ToDto(RenewalRequest r) => new { r.Id, r.CertificateId, r.TerminalId, purpose = r.Purpose.ToString(), state = r.State.ToString(), r.RequestedBy, r.Note, r.CreatedUtc, r.CompletedUtc, r.ReplacementThumbprint, revision = r.Revision };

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

    private static bool TryQuery(string? purpose, string? state, out CertificatePurpose? p, out CertificateState? s)
    {
        (p, s) = (null, null);
        if (purpose is not null)
        {
            if (!Enum.TryParse<CertificatePurpose>(purpose, true, out var pv) || !Enum.IsDefined(pv)) { return false; }
            p = pv;
        }

        if (state is not null)
        {
            if (!Enum.TryParse<CertificateState>(state, true, out var sv) || !Enum.IsDefined(sv)) { return false; }
            s = sv;
        }

        return true;
    }

    private static async Task<IResult> List(HttpContext h, CertificateService svc, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, string? region = null, string? terminalId = null, string? purpose = null,
        string? state = null, DateTimeOffset? expiresBefore = null, long after = 0, int pageSize = 100)
    {
        if (!TryQuery(purpose, state, out var p, out var s))
        {
            return ReadEndpoints.Problem(400, "Unknown purpose or state.");
        }

        var (items, next) = await svc.ListAsync(new CertificateQuery { BankCode = bank, RegionCode = region, TerminalId = terminalId, Purpose = p, State = s, ExpiresBefore = expiresBefore, AfterSeq = after, PageSize = pageSize },
            FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return TypedResults.Ok(new { items = items.Select(c => ToDto(c, svc)), nextAfter = next });
    }

    private static async Task<IResult> Get(Guid id, HttpContext h, CertificateService svc, IOptions<ApiOptions> o, CancellationToken ct) =>
        Reply(await svc.GetAsync(id, FleetEndpoints.Scope(h, o.Value.Auth), ct), c => ToDto(c, svc));

    private static async Task<IResult> Report(HttpContext h, CertificateService svc, IOptions<ApiOptions> o, CancellationToken ct, string? bank = null, string? region = null, string? purpose = null)
    {
        if (!TryQuery(purpose, null, out var p, out _))
        {
            return ReadEndpoints.Problem(400, "Unknown purpose.");
        }

        var r = await svc.ReportAsync(new CertificateQuery { BankCode = bank, RegionCode = region, Purpose = p }, FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return TypedResults.Ok(new { r.AtUtc, r.Total, buckets = r.Buckets, r.ByHealth, soonest = r.Soonest.Select(c => ToDto(c, svc)) });
    }

    private static async Task<IResult> RenewalsDue(HttpContext h, CertificateService svc, IOptions<ApiOptions> o, CancellationToken ct) =>
        TypedResults.Ok((await svc.RenewalsDueAsync(FleetEndpoints.Scope(h, o.Value.Auth), ct)).Select(c => ToDto(c, svc)));

    private static async Task<IResult> Revoked(HttpContext h, CertificateService svc, IOptions<ApiOptions> o, CancellationToken ct) =>
        TypedResults.Ok(new { note = "Advisory. Compare with the API's configured revocation list; nothing is enforced from this list.", thumbprints = await svc.RevokedThumbprintsAsync(FleetEndpoints.Scope(h, o.Value.Auth), ct) });

    private static async Task<IResult> Renewals(CertificateService svc, CancellationToken ct, string? state = null)
    {
        RenewalState? s = null;
        if (state is not null)
        {
            if (!Enum.TryParse<RenewalState>(state, true, out var sv) || !Enum.IsDefined(sv)) { return ReadEndpoints.Problem(400, "Unknown state."); }
            s = sv;
        }

        return TypedResults.Ok((await svc.RenewalsAsync(s, ct)).Select(ToDto));
    }

    private static async Task<IResult> Observe(ObserveCertificateBody b, HttpContext h, CertificateService svc, IOptions<ApiOptions> o, CancellationToken ct)
    {
        if (!Enum.TryParse<CertificatePurpose>(b.Purpose, true, out var purpose) || !Enum.IsDefined(purpose))
        {
            return ReadEndpoints.Problem(400, "Unknown purpose.");
        }

        var r = await svc.ObserveAsync(new CertificateObservation
        {
            Purpose = purpose, TerminalId = b.TerminalId, BankCode = b.BankCode, RegionCode = b.RegionCode, Thumbprint = b.Thumbprint ?? string.Empty, Subject = b.Subject ?? string.Empty, Issuer = b.Issuer ?? string.Empty,
            SerialNumber = b.SerialNumber ?? string.Empty, NotBeforeUtc = b.NotBeforeUtc, NotAfterUtc = b.NotAfterUtc, KeyAlgorithm = b.KeyAlgorithm ?? string.Empty, KeySizeBits = b.KeySizeBits, Source = b.Source ?? "API",
        }, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return r.Ok ? TypedResults.Created($"/api/v1/fleet/certificates/{r.Value!.Id}", ToDto(r.Value, svc)) : Reply(r, c => ToDto(c, svc));
    }

    private static async Task<IResult> Revoke(Guid id, RevokeCertificateBody b, HttpContext h, CertificateService svc, IOptions<ApiOptions> o, CancellationToken ct) =>
        Reply(await svc.RevokeAsync(id, b.ExpectedRevision, b.Reason ?? string.Empty, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct), c => ToDto(c, svc));

    private static async Task<IResult> OpenRenewal(Guid id, OpenRenewalBody b, HttpContext h, CertificateService svc, IOptions<ApiOptions> o, CancellationToken ct)
    {
        var r = await svc.OpenRenewalAsync(id, b?.Note, h.User.ActorName(o.Value.Auth), FleetEndpoints.Scope(h, o.Value.Auth), ct);
        return r.Ok ? TypedResults.Created($"/api/v1/fleet/certificates/renewals/{r.Value!.Id}", ToDto(r.Value)) : Reply(r, ToDto);
    }

    private static async Task<IResult> MoveRenewal(Guid id, MoveRenewalBody b, HttpContext h, CertificateService svc, IOptions<ApiOptions> o, CancellationToken ct) =>
        !Enum.TryParse<RenewalState>(b.To, true, out var to) || !Enum.IsDefined(to)
            ? ReadEndpoints.Problem(400, "Unknown state.")
            : Reply(await svc.MoveRenewalAsync(id, to, b.ExpectedRevision, FleetEndpoints.Scope(h, o.Value.Auth), ct), ToDto);
}
