using System.Security.Claims;
using System.Text.Json;
using Atm360.Api.Security;
using Atm360.CommandGateway;
using Atm360.Diagnostics;
using Atm360.RemoteOperations;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

public sealed record SubmitCommandRequest(string TerminalId, string Type, Dictionary<string, string>? Parameters, string Reason, string IdempotencyKey, string? ChangeTicket = null);

public sealed record LogsRequest(string TerminalId, string Source, int? SinceMinutes, int? MaxMegabytes, string Reason, string IdempotencyKey, string? ChangeTicket = null);

public sealed record DiagnosticRequest(string TerminalId, string? Format, string Reason, string IdempotencyKey, string? ChangeTicket = null);

public sealed record EvidenceRequest(string TerminalId, int? SinceMinutes, string Reason, string IdempotencyKey, string? ChangeTicket = null);

public sealed record ApproveRequest(string? Comment);

public sealed record OverrideRequest(string Reason);

public sealed record CancelRequest(string? Reason);

public sealed record ApprovalDto(string Approver, DateTimeOffset AtUtc, string? Comment);

public sealed record CommandDto(
    Guid Id, Guid CorrelationId, string TerminalId, string Type, string Level, string State, IReadOnlyDictionary<string, string> Parameters, string Reason, string? ChangeTicket,
    string RequestedBy, DateTimeOffset CreatedUtc, DateTimeOffset ExpiresUtc, DateTimeOffset StateChangedUtc, int ApprovalsRequired, IReadOnlyList<ApprovalDto> Approvals,
    bool EmergencyOverride, int DeliveryAttempts, string? Result, string? Error);

public sealed record CommandTypeDto(string Type, string Title, string Level, int ApprovalsRequired, bool Enabled, IReadOnlyList<string> Parameters);

/// <summary>
/// Operator side of Phase 17 (<c>/api/v1/operations</c>). Mapped only when <c>RemoteOperations:Enabled</c> is true. Every submit goes through the
/// dispatcher, which applies the allow-list, the prohibited-capability guard, authorization, idempotency and limits; these endpoints add no rules of their own.
/// </summary>
public static class OperationsEndpoints
{
    public static void MapOperationsEndpoints(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/operations").WithTags("Remote operations");
        g.MapPost("/commands", (SubmitCommandRequest b, HttpContext h, ICommandDispatcher d, IOptions<ApiOptions> o, CancellationToken ct) =>
            Submit(new CommandRequest(b.TerminalId, b.Type, b.Parameters ?? [], b.Reason, b.IdempotencyKey, Correlation(h), b.ChangeTicket), h, d, o, ct)).RequireAuthorization(Policies.Operator).WithName("SubmitCommand");
        g.MapPost("/logs", (LogsRequest b, HttpContext h, ICommandDispatcher d, IOptions<ApiOptions> o, CancellationToken ct) =>
        {
            var p = new Dictionary<string, string> { ["source"] = b.Source };
            if (b.SinceMinutes is { } s)
            {
                p["sinceMinutes"] = s.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            if (b.MaxMegabytes is { } m)
            {
                p["maxMegabytes"] = m.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            return Submit(new CommandRequest(b.TerminalId, "logs.collect", p, b.Reason, b.IdempotencyKey, Correlation(h), b.ChangeTicket), h, d, o, ct);
        }).RequireAuthorization(Policies.Operator).WithName("CollectLogs");
        MapDiagnostic(g, "/healthsnapshot", "health.snapshot", "HealthSnapshot");
        MapDiagnostic(g, "/networkdiagnostics", "network.diagnostics", "NetworkDiagnostics");
        MapDiagnostic(g, "/deviceinventory", "device.inventory", "DeviceInventory");
        g.MapPost("/evidence", (EvidenceRequest b, HttpContext h, ICommandDispatcher d, IOptions<ApiOptions> o, CancellationToken ct) =>
            Submit(new CommandRequest(b.TerminalId, "evidence.collect", b.SinceMinutes is { } s ? new Dictionary<string, string> { ["sinceMinutes"] = s.ToString(System.Globalization.CultureInfo.InvariantCulture) } : [],
                b.Reason, b.IdempotencyKey, Correlation(h), b.ChangeTicket), h, d, o, ct)).RequireAuthorization(Policies.Operator).WithName("CollectEvidence");

        g.MapGet("/catalogue", (CommandCatalogue c, RemoteOperationsOptions ro) =>
            TypedResults.Ok(c.All.Select(t => new CommandTypeDto(t.Type, t.Title, t.Level.ToString(), ro.ApprovalsFor(t.Level), ro.EnabledCommandTypes.Contains(t.Type), [.. t.Parameters.Select(p => p.Name)])))).WithName("GetCommandCatalogue");
        g.MapGet("/commands", List).WithName("ListCommands");
        g.MapGet("/commands/{id:guid}", GetOne).WithName("GetCommand");
        g.MapPost("/commands/{id:guid}/approve", async (Guid id, ApproveRequest? b, HttpContext h, ICommandDispatcher d, IOptions<ApiOptions> o, CancellationToken ct) =>
            Result(await d.ApproveAsync(id, Identity(h, o.Value.Auth), b?.Comment, ct), h)).RequireAuthorization(Policies.Supervisor).WithName("ApproveCommand");
        g.MapPost("/commands/{id:guid}/cancel", async (Guid id, CancelRequest? b, HttpContext h, ICommandDispatcher d, IOptions<ApiOptions> o, CancellationToken ct) =>
            Result(await d.CancelAsync(id, Identity(h, o.Value.Auth), b?.Reason, ct), h)).RequireAuthorization(Policies.Operator).WithName("CancelCommand");
        g.MapPost("/commands/{id:guid}/emergency-override", async (Guid id, OverrideRequest b, HttpContext h, ICommandDispatcher d, IOptions<ApiOptions> o, CancellationToken ct) =>
            Result(await d.EmergencyOverrideAsync(id, Identity(h, o.Value.Auth), b.Reason, ct), h)).RequireAuthorization(Policies.Supervisor).WithName("EmergencyOverride");

        g.MapGet("/bundles", Bundles).RequireAuthorization(Policies.Supervisor).WithName("ListBundles");
        g.MapGet("/bundles/{id}/download", Download).RequireAuthorization(Policies.Supervisor).WithName("DownloadBundle");
        g.MapGet("/audit/verify", async (HashChainAuditService audit, CancellationToken ct) => TypedResults.Ok(await audit.VerifyAsync(ct))).RequireAuthorization(Policies.Supervisor).WithName("VerifyCommandAudit");
        g.MapGet("/signing-keys", (SigningKeyRing keys) => TypedResults.Ok(new { current = keys.SigningKeyId, keys = keys.PublicKeys().Select(k => new { id = k.Id, spki = k.SpkiBase64 }) }))
            .RequireAuthorization(Policies.Supervisor).WithName("GetCommandSigningKeys");
    }

    private static void MapDiagnostic(RouteGroupBuilder g, string path, string type, string name) =>
        g.MapPost(path, (DiagnosticRequest b, HttpContext h, ICommandDispatcher d, IOptions<ApiOptions> o, CancellationToken ct) =>
            Submit(new CommandRequest(b.TerminalId, type, b.Format is null ? [] : new Dictionary<string, string> { ["format"] = b.Format }, b.Reason, b.IdempotencyKey, Correlation(h), b.ChangeTicket), h, d, o, ct))
            .RequireAuthorization(Policies.Operator).WithName(name);

    internal static OperatorIdentity Identity(HttpContext h, AuthOptions a)
    {
        var scope = ScopeContext.From(h.User, a);
        return new OperatorIdentity(h.User.ActorName(a), new HashSet<string>(h.User.FindAll(a.RoleClaim).Select(c => c.Value)), scope.All, scope.Regions,
            new HashSet<VendorFamily>(scope.Vendors.Select(v => (VendorFamily)v)), h.Connection.RemoteIpAddress?.ToString());
    }

    private static Guid? Correlation(HttpContext h) => Guid.TryParse(h.Request.Headers["X-Correlation-Id"].FirstOrDefault(), out var c) ? c : null;

    private static async Task<IResult> Submit(CommandRequest r, HttpContext h, ICommandDispatcher d, IOptions<ApiOptions> o, CancellationToken ct) =>
        Result(await d.SubmitAsync(r, Identity(h, o.Value.Auth), ct), h);

    private static IResult Result(DispatchResult r, HttpContext h)
    {
        if (r.Command is not null)
        {
            h.Response.Headers["X-Correlation-Id"] = r.Command.CorrelationId.ToString();
        }

        return r.Outcome switch
        {
            DispatchOutcome.Created => TypedResults.Created($"/api/v1/operations/commands/{r.Command!.Id}", ToDto(r.Command)),
            DispatchOutcome.Duplicate or DispatchOutcome.Updated => TypedResults.Ok(ToDto(r.Command!)),
            DispatchOutcome.NotFound or DispatchOutcome.Disabled => ReadEndpoints.Problem(404, r.Message ?? "Not found."),
            DispatchOutcome.Prohibited => ReadEndpoints.Problem(403, r.Message ?? "This platform never performs that action."),
            DispatchOutcome.Forbidden => ReadEndpoints.Problem(403, r.Message ?? "Not allowed."),
            DispatchOutcome.Conflict => ReadEndpoints.Problem(409, r.Message ?? "Conflict."),
            DispatchOutcome.Limited => ReadEndpoints.Problem(429, r.Message ?? "Too many open commands."),
            _ => ReadEndpoints.Problem(400, r.Message ?? "Invalid request."),
        };
    }

    private static async Task<IResult> List(HttpContext h, ICommandStore store, IOptions<ApiOptions> o, CancellationToken ct, string? terminalId = null, string? state = null, int? take = null)
    {
        CommandState? s = null;
        if (state is not null)
        {
            if (!Enum.TryParse<CommandState>(state, true, out var parsed))
            {
                return ReadEndpoints.Problem(400, "Unknown state.");
            }

            s = parsed;
        }

        var who = Identity(h, o.Value.Auth);
        var rows = await store.ListAsync(terminalId, s, take ?? 50, ct);
        return TypedResults.Ok(rows.Where(r => who.InScope(r.Region, r.Vendor)).Select(ToDto).ToList());
    }

    private static async Task<IResult> GetOne(Guid id, HttpContext h, ICommandStore store, IOptions<ApiOptions> o, CancellationToken ct)
    {
        var r = await store.GetAsync(id, ct);
        return r is null || !Identity(h, o.Value.Auth).InScope(r.Region, r.Vendor) ? ReadEndpoints.NotFound() : TypedResults.Ok(ToDto(r));
    }

    private static async Task<IResult> Bundles(HttpContext h, FileEvidenceStore store, IDeviceDirectory devices, IOptions<ApiOptions> o, CancellationToken ct, string? terminalId = null, int? take = null)
    {
        var who = Identity(h, o.Value.Auth);
        var visible = new List<BundleMeta>();
        var scopeCache = new Dictionary<string, bool>();
        foreach (var b in await store.ListAsync(terminalId, take ?? 50, ct))
        {
            if (!scopeCache.TryGetValue(b.TerminalId, out var ok))
            {
                var t = await devices.FindByTerminalAsync(b.TerminalId, ct);
                ok = t is not null && who.InScope(t.Region, t.Vendor);
                scopeCache[b.TerminalId] = ok;
            }

            if (ok)
            {
                visible.Add(b);
            }
        }

        return TypedResults.Ok(visible);
    }

    private static async Task<IResult> Download(string id, HttpContext h, FileEvidenceStore store, IDeviceDirectory devices, ICommandAuditService audit, IOptions<ApiOptions> o, CancellationToken ct)
    {
        var who = Identity(h, o.Value.Auth);
        var meta = await store.GetAsync(id, ct);
        var target = meta is null ? null : await devices.FindByTerminalAsync(meta.TerminalId, ct);
        if (meta is null || target is null || !who.InScope(target.Region, target.Vendor))
        {
            return ReadEndpoints.NotFound();
        }

        var opened = await store.OpenAsync(id, who.Name, ct);
        if (opened is null)
        {
            return ReadEndpoints.NotFound();
        }

        await audit.AppendAsync(new AuditEntry("EvidenceDownloaded", who.Name, "User", meta.CorrelationId, meta.CommandId, meta.TerminalId, $"bundle={id}; sha256={meta.Sha256}", who.SourceIp), ct);
        h.Response.Headers["X-Bundle-Sha256"] = meta.Sha256;
        return TypedResults.File(opened.Value.Content, meta.ContentType, meta.FileName);
    }

    internal static CommandDto ToDto(CommandRecord r) => new(r.Id, r.CorrelationId, r.TerminalId, r.Type, r.Level.ToString(), r.State.ToString(), r.Parameters, r.Reason, r.ChangeTicket, r.RequestedBy,
        r.CreatedUtc, r.ExpiresUtc, r.StateChangedUtc, r.ApprovalsRequired, [.. r.Approvals.Select(a => new ApprovalDto(a.Approver, a.AtUtc, a.Comment))], r.EmergencyOverride, r.DeliveryAttempts, r.Result, r.Error);
}

public sealed record ReportRequest(bool Success, string? Summary, string? Error);

public sealed record RejectRequest(string Reason);

/// <summary>Agent side (<c>/api/v1/ingest/commands</c> and <c>/api/v1/ingest/evidence</c>), authenticated by the agent's client certificate. The terminal always comes from the certificate.</summary>
public static class OperationsAgentEndpoints
{
    public static void MapOperationsAgentEndpoints(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/ingest").WithTags("Agent operations").RequireAuthorization(Policies.Agent).RequireRateLimiting("ingest");
        g.MapPost("/commands/next", async (HttpContext h, AgentGateway gw, CancellationToken ct) =>
        {
            var env = await gw.LeaseNextAsync(Terminal(h), ct);
            return env is null ? Results.NoContent() : Results.Ok(env);
        }).WithName("PollCommand");
        g.MapPost("/commands/{id:guid}/accept", async (Guid id, HttpContext h, AgentGateway gw, CancellationToken ct) => Map(await gw.AcceptAsync(id, Terminal(h), ct))).WithName("AcceptCommand");
        g.MapPost("/commands/{id:guid}/start", async (Guid id, HttpContext h, AgentGateway gw, CancellationToken ct) => Map(await gw.StartAsync(id, Terminal(h), ct))).WithName("StartCommand");
        g.MapPost("/commands/{id:guid}/reject", async (Guid id, RejectRequest b, HttpContext h, AgentGateway gw, CancellationToken ct) => Map(await gw.RejectAsync(id, Terminal(h), b.Reason, ct))).WithName("RejectCommand");
        g.MapPost("/commands/{id:guid}/complete", async (Guid id, ReportRequest b, HttpContext h, AgentGateway gw, CancellationToken ct) =>
            Map(await gw.CompleteAsync(id, Terminal(h), b.Success, b.Summary, b.Error, ct))).WithName("CompleteCommand");
        g.MapPost("/evidence", Evidence).WithName("UploadEvidence");
    }

    private static string Terminal(HttpContext h) => h.User.FindFirstValue(IngestEndpoints.TerminalClaim) ?? string.Empty;

    private static IResult Map(GatewayResult r) => r.Outcome switch
    {
        GatewayOutcome.Ok => TypedResults.Ok(new { state = r.Command?.State.ToString() }),
        GatewayOutcome.NotFound => ReadEndpoints.NotFound(),
        _ => ReadEndpoints.Problem(409, r.Message ?? "Conflict."),
    };

    private static async Task<IResult> Evidence(HttpContext h, EvidenceIntake intake, RemoteOperationsOptions ro, CancellationToken ct)
    {
        if (h.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } f)
        {
            f.MaxRequestBodySize = (ro.MaxBundleMegabytes * 1024L * 1024) + 1024;
        }

        var q = h.Request.Headers;
        if (!Guid.TryParse(q["X-Command-Id"].FirstOrDefault(), out var commandId))
        {
            return ReadEndpoints.Problem(400, "X-Command-Id is required.");
        }

        PackageSigner.Signature? sig = null;
        IReadOnlyList<CustodyEntry> custody = [];
        try
        {
            if (q["X-Signature"].FirstOrDefault() is { Length: > 0 } sh)
            {
                sig = JsonSerializer.Deserialize<PackageSigner.Signature>(Convert.FromBase64String(sh), BundleBuilder.Json);
            }

            if (q["X-Custody"].FirstOrDefault() is { Length: > 0 } ch)
            {
                custody = JsonSerializer.Deserialize<List<CustodyEntry>>(Convert.FromBase64String(ch), BundleBuilder.Json) ?? [];
            }
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return ReadEndpoints.Problem(400, "The signature or custody header is not valid.");
        }

        var req = new IntakeRequest(Terminal(h), commandId, Clip(q["X-Bundle-Kind"].FirstOrDefault()), Clip(q["X-Bundle-Format"].FirstOrDefault()), Clip(q["X-File-Name"].FirstOrDefault()),
            h.Request.ContentType ?? "application/octet-stream", Clip(q["X-Sha256"].FirstOrDefault()), q["X-Encrypted"].FirstOrDefault() == "true", sig, custody);
        try
        {
            var r = await intake.ReceiveAsync(req, h.Connection.ClientCertificate, h.Request.Body, ct);
            return r.Ok ? TypedResults.Created($"/api/v1/operations/bundles/{r.Bundle!.Id}", new { id = r.Bundle.Id, sha256 = r.Bundle.Sha256 }) : ReadEndpoints.Problem(r.Status, r.Message ?? "Refused.");
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException)
        {
            return ReadEndpoints.Problem(413, "The upload is too large.");
        }
        catch (InvalidDataException ex)
        {
            return ReadEndpoints.Problem(422, ex.Message);
        }
    }

    private static string Clip(string? s) => s is null ? string.Empty : s.Length > 200 ? s[..200] : s;
}
