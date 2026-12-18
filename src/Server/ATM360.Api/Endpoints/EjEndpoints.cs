using Atm360.Api.Security;
using Atm360.CommandGateway;
using Atm360.Ej;
using Atm360.RemoteOperations;
using Atm360.Api.Contracts;
using Microsoft.AspNetCore.Http.Features;
using System.Security.Claims;

namespace Atm360.Api.Endpoints;

public sealed class EjServerOptions
{
    public bool Enabled { get; set; }

    /// <summary>Directory for encrypted EJ blobs and the key files. Must be outside any web root.</summary>
    public string StorePath { get; set; } = string.Empty;

    public string KeyId { get; set; } = "ej-1";

    public int MaxBatchMegabytes { get; set; } = 8;

    /// <summary>Largest journal download in megabytes. A larger range is refused and must be asked for in parts.</summary>
    public int MaxDownloadMegabytes { get; set; } = 20;

    /// <summary>File holding the key (32+ bytes, raw or Base64) that seals the EJ access audit chain. Required outside Development.</summary>
    public string AccessAuditKeyFile { get; set; } = string.Empty;
}

/// <summary>The key that seals the EJ access chain. Held so the verify endpoint can recompute hashes; never returned or logged.</summary>
public sealed class EjAccessKey(byte[] bytes)
{
    public byte[] Bytes { get; } = bytes;
}

/// <summary>Agent side of EJ collection (<c>/api/v1/ingest/ej/batches</c>). The terminal comes from the client certificate. Content is never logged.</summary>
public static class EjEndpoints
{
    public static bool AddAtm360Ej(this IServiceCollection services, IConfiguration config, string? connectionString = null, bool isDevelopment = false)
    {
        var o = config.GetSection("Ej").Get<EjServerOptions>() ?? new EjServerOptions();
        if (!o.Enabled) { return false; }
        if (string.IsNullOrWhiteSpace(o.StorePath) || !Path.IsPathRooted(o.StorePath)) { throw new InvalidOperationException("Ej:StorePath must be an absolute directory when Ej:Enabled is true."); }
        services.AddSingleton(o);
        services.AddSingleton<IEjKeyProvider>(_ => new ProtectedFileKeyProvider(Path.Combine(o.StorePath, "keys"), new DpapiKeyProtector(), o.KeyId));
        services.AddSingleton(sp => new EncryptedBlobStore(Path.Combine(o.StorePath, "blobs"), sp.GetRequiredService<IEjKeyProvider>()));
        if (o.MaxDownloadMegabytes is < 1 or > 200) { throw new InvalidOperationException("Ej:MaxDownloadMegabytes must be 1 to 200."); }
        var auditKey = LoadAccessKey(o, isDevelopment);
        services.AddSingleton(new EjAccessKey(auditKey));
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            services.AddSingleton<IEjBatchIndex>(new SqlEjBatchIndex(connectionString));
            services.AddSingleton<IEjCatalog>(new SqlEjCatalog(connectionString));
            services.AddSingleton<IEjAccessSink>(new SqlEjAccessSink(connectionString));
        }
        else
        {
            services.AddSingleton<IEjBatchIndex>(new InMemoryEjBatchIndex());
            services.AddSingleton<IEjAccessSink>(new InMemoryEjAccessSink());
        }

        services.AddSingleton<IEjAccessAudit>(sp => new EjAccessChain(sp.GetRequiredService<IEjAccessSink>(), auditKey, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new EjContentReader(sp.GetRequiredService<EncryptedBlobStore>(), sp.GetRequiredService<IEjBatchIndex>()));

        services.AddSingleton(sp => new EjIngest(sp.GetRequiredService<EncryptedBlobStore>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<IEjBatchIndex>()));
        return true;
    }

    private static byte[] LoadAccessKey(EjServerOptions o, bool isDevelopment)
    {
        if (string.IsNullOrWhiteSpace(o.AccessAuditKeyFile))
        {
            return isDevelopment ? System.Security.Cryptography.RandomNumberGenerator.GetBytes(32) : throw new InvalidOperationException("Ej:AccessAuditKeyFile is required.");
        }

        var raw = File.ReadAllBytes(o.AccessAuditKeyFile);
        byte[] key;
        try { key = Convert.FromBase64String(System.Text.Encoding.ASCII.GetString(raw).Trim()); }
        catch (FormatException) { key = raw; }
        return key.Length >= 32 ? key : throw new InvalidOperationException("The EJ access audit key must be at least 32 bytes.");
    }

    /// <summary>Portal read side (<c>/api/v1/ej/sources</c>), Supervisor and above. Metadata only: counts, sequence and times. Journal content has no read endpoint here.</summary>
    public static void MapEjReadEndpoints(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/ej").WithTags("EJ").RequireAuthorization(Policies.Supervisor);
        g.MapGet("/sources", async (string? terminalId, int? take, IEjCatalog catalog, CancellationToken ct) =>
        {
            var t = string.IsNullOrWhiteSpace(terminalId) ? null : terminalId.Trim();
            if (t is { Length: > 50 }) { return ReadEndpoints.Problem(400, "terminalId is too long."); }
            var rows = await catalog.ListSourcesAsync(t, take ?? 100, ct);
            return TypedResults.Ok(rows.Select(r => new Atm360.Api.Contracts.EjSourceDto(r.TerminalId, r.RootId, r.SourceFileName, r.Batches, r.LastSequence, r.Bytes, r.GapBatches, r.LastReceivedUtc)));
        }).WithName("ListEjSources");

        // Checks the EJ access chain end to end. Metadata only: it returns whether the chain holds and the first bad sequence, never any row.
        g.MapGet("/access-audit/verify", async (IEjAccessSink sink, EjAccessKey key, CancellationToken ct) =>
        {
            var rows = await sink.ReadAllAsync(ct);
            var check = EjAccessChain.Verify(rows, key.Bytes);
            return TypedResults.Ok(new Atm360.Api.Contracts.EjAccessVerifyDto(check.Ok, rows.Count, check.BadSeq, check.Problem));
        }).WithName("VerifyEjAccessAudit");

        // Journal content. Needs the exact EjReader role, a reason, and a terminal in the caller's scope. The access is written to the audit chain before any content is opened;
        // if it cannot be written, nothing is returned. The response is a plain text attachment that is never cached. Content is not logged anywhere.
        api.MapPost("/ej/download", async (EjDownloadRequest b, HttpContext h, IDeviceDirectory devices, EjContentReader reader, IEjAccessAudit audit, EjServerOptions o, Microsoft.Extensions.Options.IOptions<ApiOptions> opt, CancellationToken ct) =>
        {
            var reason = b.Reason?.Trim() ?? string.Empty;
            if (reason.Length is < EjAccessChain.MinDownloadReasonLength or > 150) { return ReadEndpoints.Problem(400, "Give a reason of 5 to 150 characters."); }
            if (b.TerminalId is not { Length: > 0 and <= 50 } || b.RootId is not { Length: > 0 and <= 50 } || b.SourceFileName is not { Length: > 0 and <= 260 }) { return ReadEndpoints.Problem(400, "The terminal, root or file name is missing or too long."); }
            if (b.FromSequence < 1 || b.ToSequence < b.FromSequence || b.ToSequence - b.FromSequence >= EjContentReader.MaxBatches) { return ReadEndpoints.Problem(400, $"Ask for a range of 1 to {EjContentReader.MaxBatches} batches."); }

            var who = OperationsEndpoints.Identity(h, opt.Value.Auth);
            var target = await devices.FindByTerminalAsync(b.TerminalId, ct);
            if (target is null || !who.InScope(target.Region, target.Vendor)) { return ReadEndpoints.NotFound(); }

            var max = o.MaxDownloadMegabytes * 1024L * 1024;
            var source = new EjSource(b.RootId, b.SourceFileName);
            var plan = await reader.PlanAsync(b.TerminalId, source, b.FromSequence, b.ToSequence, max, ct);
            if (plan.Outcome == EjPlanOutcome.NotFound) { return ReadEndpoints.NotFound(); }
            if (plan.Outcome is EjPlanOutcome.TooLarge or EjPlanOutcome.TooManyBatches) { return ReadEndpoints.Problem(413, $"That range is over the {o.MaxDownloadMegabytes} MB limit. Ask for a smaller range."); }

            var tag = $" [{b.RootId}/{b.SourceFileName} #{plan.Batches[0].Sequence}-{plan.Batches[^1].Sequence}]";
            var recorded = reason + tag;
            try
            {
                await audit.AppendAsync(new EjAccessEntry(who.Name, "Download", target.AtmId, recorded.Length > EjAccessChain.MaxReasonLength ? recorded[..EjAccessChain.MaxReasonLength] : recorded, who.SourceIp), ct);
            }
            catch (InvalidOperationException)
            {
                return ReadEndpoints.Problem(503, "The access could not be recorded, so the journal was not released.");
            }

            var data = reader.Read(plan, max);
            if (data is null) { return ReadEndpoints.Problem(422, "The stored journal could not be verified, so nothing was released."); }
            h.Response.Headers.CacheControl = "no-store";
            h.Response.Headers["X-Ej-Batches"] = plan.Batches.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            h.Response.Headers["X-Ej-Masked"] = plan.AllMasked ? "true" : "false";
            if (plan.Gaps.Count > 0) { h.Response.Headers["X-Ej-Gaps"] = string.Join(",", plan.Gaps.Take(20).Select(g => $"{g.From}-{g.To}")); }
            return TypedResults.File(data, "text/plain; charset=utf-8", $"ej-{b.TerminalId}-{plan.Batches[0].Sequence}-{plan.Batches[^1].Sequence}.txt");
        }).RequireAuthorization(Policies.EjRead).WithTags("EJ").WithName("DownloadEj");
    }

    public static void MapEjAgentEndpoints(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/ingest/ej").WithTags("Agent EJ").RequireAuthorization(Policies.Agent).RequireRateLimiting("ingest");
        g.MapPost("/batches", async (EjBatch b, HttpContext h, EjIngest ingest, EjServerOptions o, CancellationToken ct) =>
        {
            if (h.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } f) { f.MaxRequestBodySize = (o.MaxBatchMegabytes * 1024L * 1024 * 2) + 4096; }
            var terminal = h.User.FindFirstValue(IngestEndpoints.TerminalClaim) ?? string.Empty;
            if (terminal.Length == 0) { return ReadEndpoints.Problem(401, "No terminal identity."); }
            if (b.Data is null || b.Data.Length == 0 || b.Data.Length > o.MaxBatchMegabytes * 1024L * 1024) { return ReadEndpoints.Problem(400, "Batch size is not acceptable."); }
            if (b.Source is null || string.IsNullOrWhiteSpace(b.Source.RootId) || string.IsNullOrWhiteSpace(b.Source.Name)) { return ReadEndpoints.Problem(400, "Batch source is required."); }
            var ack = await ingest.AcceptAsync(terminal, b, ct);
            return ack.Outcome == EjAckOutcome.Corrupt ? ReadEndpoints.Problem(422, "The batch hash does not match.") : TypedResults.Ok(ack);
        }).WithName("UploadEjBatch");
    }
}
