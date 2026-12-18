using System.Security.Claims;
using Atm360.Api.Security;
using Atm360.CommandGateway;
using Atm360.FileTransfer;
using Atm360.RemoteOperations;
using Microsoft.AspNetCore.Http.Features;

namespace Atm360.Api.Endpoints;

public sealed class FileTransferServerOptions
{
    public bool Enabled { get; set; }

    /// <summary>Absolute folder for received files, outside any web root. The server picks the file name from the transfer id; no agent input names a path.</summary>
    public string StorePath { get; set; } = string.Empty;

    public int MaxFileMegabytes { get; set; } = 200;

    public int MaxChunkKilobytes { get; set; } = 4096;
}

public sealed record BeginTransferRequest(long Size, int ChunkSize, string Sha256);

/// <summary>
/// Agent side of <c>file.pull</c> (<c>/api/v1/ingest/transfers</c>). A transfer id is the id of a file.pull command that is assigned to the calling terminal and is currently running, so an agent
/// can only upload for a command an approved operator requested for it. Bytes are written to a folder the server owns, named from the id.
/// </summary>
public static class TransferEndpoints
{
    public static bool AddAtm360FileTransfer(this IServiceCollection services, IConfiguration config, string? connectionString = null)
    {
        var o = config.GetSection("FileTransfer").Get<FileTransferServerOptions>() ?? new FileTransferServerOptions();
        if (!o.Enabled) { return false; }
        if (string.IsNullOrWhiteSpace(o.StorePath) || !Path.IsPathRooted(o.StorePath)) { throw new InvalidOperationException("FileTransfer:StorePath must be an absolute directory when FileTransfer:Enabled is true."); }
        if (o.MaxFileMegabytes is < 1 or > 2000 || o.MaxChunkKilobytes is < 16 or > 16384) { throw new InvalidOperationException("FileTransfer size limits are out of range."); }
        services.AddSingleton(o);
        services.AddSingleton<ITransferLog>(string.IsNullOrWhiteSpace(connectionString) ? new InMemoryTransferLog() : new SqlTransferLog(connectionString));
        services.AddSingleton(new TransferHost(Path.Combine(o.StorePath, "received"), o.MaxFileMegabytes * 1024L * 1024));
        return true;
    }

    /// <summary>Operator read side, <c>GET /api/v1/operations/transfers</c> (Supervisor). Names a root and a relative name, never a server path.</summary>
    public static void MapTransferReadEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGet("/operations/transfers", async (string? terminalId, int? take, ITransferLog log, CancellationToken ct) =>
        {
            var t = string.IsNullOrWhiteSpace(terminalId) ? null : terminalId.Trim();
            if (t is { Length: > 50 }) { return ReadEndpoints.Problem(400, "terminalId is too long."); }
            var rows = await log.ListAsync(t, take ?? 100, ct);
            return TypedResults.Ok(rows.Select(r => new Atm360.Api.Contracts.TransferDto(r.TransferId, r.CommandId, r.TerminalId, r.Direction.ToString(), r.RootId, r.RelativeName, r.SizeBytes, r.ConfirmedOffset, r.Sha256, r.State.ToString(), r.Attempts, r.StartedUtc, r.UpdatedUtc, r.CompletedUtc, r.Error)));
        }).RequireAuthorization(Policies.Supervisor).WithTags("Remote operations").WithName("ListTransfers");
    }

    public static void MapTransferAgentEndpoints(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/ingest/transfers").WithTags("Agent file transfer").RequireAuthorization(Policies.Agent).RequireRateLimiting("ingest");

        g.MapPost("/{id:guid}/begin", async (Guid id, BeginTransferRequest b, HttpContext h, ICommandStore store, TransferHost host, ITransferLog log, TimeProvider time, FileTransferServerOptions o, CancellationToken ct) =>
        {
            var (cmd, refused) = await Guard(id, h, store, ct);
            if (refused is not null) { return refused; }
            if (b.Size < 0 || b.Size > o.MaxFileMegabytes * 1024L * 1024 || b.ChunkSize < 1024 || b.ChunkSize > o.MaxChunkKilobytes * 1024 || b.Sha256 is not { Length: 64 }) { return ReadEndpoints.Problem(400, "The transfer size, chunk size or hash is not acceptable."); }
            PathPolicy.IsSafeTransferName(cmd!.Parameters.GetValueOrDefault("name"), out var rootId, out var relative);
            try
            {
                var offset = await host.BeginAsync(id, b.Size, b.ChunkSize, b.Sha256, ct);
                var now = time.GetUtcNow();
                await log.BeginAsync(new TransferRecord(id, cmd.Id, cmd.AtmId, cmd.TerminalId, TransferDirection.AtmToServer, rootId, relative, b.Size, b.ChunkSize, offset, b.Sha256.ToLowerInvariant(), TransferState.Running, 1, now, now, null, null), ct);
                return TypedResults.Ok(new { confirmedOffset = offset });
            }
            catch (InvalidOperationException)
            {
                return ReadEndpoints.Problem(413, "The file is over the server's size limit.");
            }
        }).WithName("BeginTransfer");

        g.MapPut("/{id:guid}/chunk", async (Guid id, HttpContext h, ICommandStore store, TransferHost host, ITransferLog log, TimeProvider time, FileTransferServerOptions o, CancellationToken ct) =>
        {
            if ((await Guard(id, h, store, ct)).Refused is { } refused) { return refused; }
            if (h.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } f) { f.MaxRequestBodySize = (o.MaxChunkKilobytes * 1024L) + 1024; }
            if (!long.TryParse(h.Request.Headers["X-Offset"].FirstOrDefault(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var offset) || h.Request.Headers["X-Chunk-Sha256"].FirstOrDefault() is not { Length: 64 } sha)
            {
                return ReadEndpoints.Problem(400, "X-Offset and X-Chunk-Sha256 are required.");
            }

            using var ms = new MemoryStream();
            await h.Request.Body.CopyToAsync(ms, ct);
            try
            {
                var ack = await host.SendChunkAsync(id, offset, ms.ToArray(), sha, ct);
                await log.ProgressAsync(id, ack.ConfirmedOffset, time.GetUtcNow(), ct);
                return TypedResults.Ok(ack);
            }
            catch (InvalidOperationException) { return ReadEndpoints.Problem(409, "Unknown transfer. Begin it first."); }
        }).WithName("SendTransferChunk");

        g.MapPost("/{id:guid}/complete", async (Guid id, HttpContext h, ICommandStore store, TransferHost host, ITransferLog log, TimeProvider time, CancellationToken ct) =>
        {
            if ((await Guard(id, h, store, ct)).Refused is { } refused) { return refused; }
            try
            {
                var r = await host.CompleteAsync(id, ct);
                await log.FinishAsync(id, r.Ok ? TransferState.Completed : TransferState.Failed, r.Sha256, r.Error, time.GetUtcNow(), ct);
                return r.Ok ? TypedResults.Ok(r) : ReadEndpoints.Problem(422, r.Error ?? "The file could not be verified.");
            }
            catch (InvalidOperationException) { return ReadEndpoints.Problem(409, "Unknown transfer. Begin it first."); }
        }).WithName("CompleteTransfer");
    }

    /// <summary>The id must be a running file.pull command for the calling terminal. Anything else is reported as not found, so ids cannot be probed.</summary>
    private static async Task<(CommandRecord? Command, IResult? Refused)> Guard(Guid id, HttpContext h, ICommandStore store, CancellationToken ct)
    {
        var terminal = h.User.FindFirstValue(IngestEndpoints.TerminalClaim) ?? string.Empty;
        var c = terminal.Length == 0 ? null : await store.GetAsync(id, ct);
        return c is { Type: "file.pull", State: CommandState.Executing } && string.Equals(c.TerminalId, terminal, StringComparison.Ordinal) ? (c, null) : (null, ReadEndpoints.NotFound());
    }
}
