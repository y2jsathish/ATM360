using Atm360.Api.Security;
using Atm360.CommandGateway;
using Atm360.Ej;
using Atm360.RemoteOperations;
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
}

/// <summary>Agent side of EJ collection (<c>/api/v1/ingest/ej/batches</c>). The terminal comes from the client certificate. Content is never logged.</summary>
public static class EjEndpoints
{
    public static bool AddAtm360Ej(this IServiceCollection services, IConfiguration config, string? connectionString = null)
    {
        var o = config.GetSection("Ej").Get<EjServerOptions>() ?? new EjServerOptions();
        if (!o.Enabled) { return false; }
        if (string.IsNullOrWhiteSpace(o.StorePath) || !Path.IsPathRooted(o.StorePath)) { throw new InvalidOperationException("Ej:StorePath must be an absolute directory when Ej:Enabled is true."); }
        services.AddSingleton(o);
        services.AddSingleton<IEjKeyProvider>(_ => new ProtectedFileKeyProvider(Path.Combine(o.StorePath, "keys"), new DpapiKeyProtector(), o.KeyId));
        services.AddSingleton(sp => new EncryptedBlobStore(Path.Combine(o.StorePath, "blobs"), sp.GetRequiredService<IEjKeyProvider>()));
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            services.AddSingleton<IEjBatchIndex>(new SqlEjBatchIndex(connectionString));
            services.AddSingleton<IEjCatalog>(new SqlEjCatalog(connectionString));
        }

        services.AddSingleton(sp => new EjIngest(sp.GetRequiredService<EncryptedBlobStore>(), sp.GetRequiredService<TimeProvider>(), sp.GetService<IEjBatchIndex>()));
        return true;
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
