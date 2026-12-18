using System.Security.Claims;
using Atm360.Api.Security;
using Atm360.CommandGateway;
using Atm360.FileTransfer;
using Atm360.RemoteOperations;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Endpoints;

public sealed class FileTransferServerOptions
{
    public bool Enabled { get; set; }

    /// <summary>Absolute folder for received files, outside any web root. The server picks the file name from the transfer id; no agent input names a path.</summary>
    public string StorePath { get; set; } = string.Empty;

    public int MaxFileMegabytes { get; set; } = 200;

    public int MaxChunkKilobytes { get; set; } = 4096;

    /// <summary>A transfer with no progress for this long is marked Failed by the sweeper. Keep it longer than the command timeout (30 minutes).</summary>
    public int AbandonedAfterMinutes { get; set; } = 90;

    /// <summary>Absolute folder of files that <c>file.push</c> may send. Filled by administrators on the server or by a Supervisor through the portal (no overwrite, no executables, audited). Empty turns push off.</summary>
    public string OutboundPath { get; set; } = string.Empty;
}

public sealed record DoneRequest(bool Ok, string? Error);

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
        if (o.OutboundPath.Length > 0 && !Path.IsPathRooted(o.OutboundPath)) { throw new InvalidOperationException("FileTransfer:OutboundPath must be an absolute directory when set."); }
        services.AddSingleton(o);
        services.AddSingleton<ITransferLog>(string.IsNullOrWhiteSpace(connectionString) ? new InMemoryTransferLog() : new SqlTransferLog(connectionString));
        services.AddHostedService<TransferSweeper>();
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

        // Received files: a Supervisor in scope of the terminal may download a completed ATM-to-server transfer. Every download is audited.
        api.MapGet("/operations/transfers/{id:guid}/download", async (Guid id, HttpContext h, ITransferLog log, TransferHost host, IDeviceDirectory devices, ICommandAuditService audit, IOptions<ApiOptions> opt, CancellationToken ct) =>
        {
            var who = OperationsEndpoints.Identity(h, opt.Value.Auth);
            var t = (await log.ListAsync(null, 1000, ct)).FirstOrDefault(r => r.TransferId == id);
            var target = t is null ? null : await devices.FindByTerminalAsync(t.TerminalId, ct);
            if (t is null || t.Direction != TransferDirection.AtmToServer || t.State != TransferState.Completed || target is null || !who.InScope(target.Region, target.Vendor)) { return ReadEndpoints.NotFound(); }
            var path = host.PathFor(id);
            if (!File.Exists(path)) { return ReadEndpoints.NotFound(); }
            await audit.AppendAsync(new AuditEntry("TransferDownloaded", who.Name, "User", t.CommandId, t.CommandId, t.TerminalId, $"transfer={id}; name={t.RootId}/{t.RelativeName}; sha256={t.Sha256}", who.SourceIp), ct);
            h.Response.Headers["X-File-Sha256"] = t.Sha256;
            var download = Path.GetFileName(t.RelativeName.Replace('/', Path.DirectorySeparatorChar));
            return TypedResults.File(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan), "application/octet-stream", download.Length == 0 ? id.ToString("N") : download);
        }).RequireAuthorization(Policies.Supervisor).WithTags("Remote operations").WithName("DownloadTransfer");

        // Push library: files that file.push may send. Flat folder, names are single safe segments, never overwritten.
        api.MapGet("/operations/transfer-library", async (FileTransferServerOptions o, CancellationToken ct) =>
        {
            if (o.OutboundPath.Length == 0) { return TypedResults.Ok(Array.Empty<Atm360.Api.Contracts.LibraryFileDto>()); }
            var files = await new PushLibrary(o.OutboundPath, o.MaxFileMegabytes * 1024L * 1024).ListAsync(ct);
            return TypedResults.Ok(files.Select(f => new Atm360.Api.Contracts.LibraryFileDto(f.Name, f.SizeBytes, f.Sha256, f.ModifiedUtc)).ToArray());
        }).RequireAuthorization(Policies.Supervisor).WithTags("Remote operations").WithName("ListTransferLibrary");

        api.MapPut("/operations/transfer-library/{name}", async (string name, HttpContext h, FileTransferServerOptions o, ICommandAuditService audit, IOptions<ApiOptions> opt, CancellationToken ct) =>
        {
            if (o.OutboundPath.Length == 0) { return ReadEndpoints.Problem(409, "File push is not set up on this server."); }
            var max = o.MaxFileMegabytes * 1024L * 1024;
            if (h.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } f) { f.MaxRequestBodySize = max; }
            if (h.Request.ContentLength is > 0 and var len && len > max) { return ReadEndpoints.Problem(413, "The file is over the server's size limit."); }
            var r = await new PushLibrary(o.OutboundPath, max).AddAsync(name, h.Request.Body, ct);
            switch (r.Outcome)
            {
                case LibraryOutcome.Added:
                    var who = OperationsEndpoints.Identity(h, opt.Value.Auth);
                    await audit.AppendAsync(new AuditEntry("LibraryFileUploaded", who.Name, "User", Guid.NewGuid(), null, null, $"name={name}; size={r.File!.SizeBytes}; sha256={r.File.Sha256}", who.SourceIp), ct);
                    return TypedResults.Ok(new Atm360.Api.Contracts.LibraryFileDto(r.File.Name, r.File.SizeBytes, r.File.Sha256, r.File.ModifiedUtc));
                case LibraryOutcome.BadName: return ReadEndpoints.Problem(400, "The file name is not acceptable. Use a plain name that is not an executable type.");
                case LibraryOutcome.Exists: return ReadEndpoints.Problem(409, "A library file with that name already exists. Choose a new name; files are never overwritten.");
                case LibraryOutcome.TooLarge: return ReadEndpoints.Problem(413, "The file is over the server's size limit.");
                case LibraryOutcome.Empty: return ReadEndpoints.Problem(400, "The file is empty.");
                default: return ReadEndpoints.Problem(409, "The file could not be stored.");
            }
        }).RequireAuthorization(Policies.Supervisor).RequireRateLimiting("ingest").WithTags("Remote operations").WithName("UploadTransferLibraryFile");
    }

    public static void MapTransferAgentEndpoints(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/ingest/transfers").WithTags("Agent file transfer").RequireAuthorization(Policies.Agent).RequireRateLimiting("ingest");

        g.MapPost("/{id:guid}/begin", async (Guid id, BeginTransferRequest b, HttpContext h, ICommandStore store, TransferHost host, ITransferLog log, TimeProvider time, FileTransferServerOptions o, CancellationToken ct) =>
        {
            var (cmd, refused) = await Guard(id, h, store, "file.pull", ct);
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
            if ((await Guard(id, h, store, "file.pull", ct)).Refused is { } refused) { return refused; }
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
            if ((await Guard(id, h, store, "file.pull", ct)).Refused is { } refused) { return refused; }
            try
            {
                var r = await host.CompleteAsync(id, ct);
                await log.FinishAsync(id, r.Ok ? TransferState.Completed : TransferState.Failed, r.Sha256, r.Error, time.GetUtcNow(), ct);
                return r.Ok ? TypedResults.Ok(r) : ReadEndpoints.Problem(422, r.Error ?? "The file could not be verified.");
            }
            catch (InvalidOperationException) { return ReadEndpoints.Problem(409, "Unknown transfer. Begin it first."); }
        }).WithName("CompleteTransfer");

        // ---- file.push: the ATM pulls a library file. The command's own parameters decide the file; the agent sends nothing that names one. ----
        g.MapGet("/{id:guid}/info", async (Guid id, HttpContext h, ICommandStore store, ITransferLog log, TimeProvider time, FileTransferServerOptions o, CancellationToken ct) =>
        {
            var (cmd, refused) = await Guard(id, h, store, "file.push", ct);
            if (refused is not null) { return refused; }
            var (file, why) = ResolveSource(cmd!, o);
            if (file is null) { return ReadEndpoints.Problem(409, why!); }
            var approved = cmd!.Parameters.GetValueOrDefault("sha256", string.Empty).ToLowerInvariant();
            string actual;
            await using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                actual = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
            }

            if (!string.Equals(actual, approved, StringComparison.Ordinal)) { return ReadEndpoints.Problem(409, "The library file does not match the approved hash."); }
            var size = new FileInfo(file).Length;
            PathPolicy.IsSafeTransferName(cmd.Parameters.GetValueOrDefault("name"), out var rootId, out var relative);
            var now = time.GetUtcNow();
            await log.BeginAsync(new TransferRecord(id, cmd.Id, cmd.AtmId, cmd.TerminalId, TransferDirection.ServerToAtm, rootId, relative, size, 0, 0, actual, TransferState.Running, 1, now, now, null, null), ct);
            return TypedResults.Ok(new { size, sha256 = actual });
        }).WithName("PushInfo");

        g.MapGet("/{id:guid}/data", async (Guid id, long offset, int length, HttpContext h, ICommandStore store, ITransferLog log, TimeProvider time, FileTransferServerOptions o, CancellationToken ct) =>
        {
            var (cmd, refused) = await Guard(id, h, store, "file.push", ct);
            if (refused is not null) { return refused; }
            var (file, why) = ResolveSource(cmd!, o);
            if (file is null) { return ReadEndpoints.Problem(409, why!); }
            if (offset < 0 || length < 1 || length > o.MaxChunkKilobytes * 1024) { return ReadEndpoints.Problem(400, "Offset or length is not acceptable."); }
            await using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
            if (offset >= fs.Length) { return ReadEndpoints.Problem(400, "Offset is past the end of the file."); }
            var buf = new byte[(int)Math.Min(length, fs.Length - offset)];
            fs.Position = offset;
            await fs.ReadExactlyAsync(buf, ct);
            await log.ProgressAsync(id, offset + buf.Length, time.GetUtcNow(), ct);
            return Results.File(buf, "application/octet-stream");
        }).WithName("PushData");

        g.MapPost("/{id:guid}/done", async (Guid id, DoneRequest b, HttpContext h, ICommandStore store, ITransferLog log, TimeProvider time, CancellationToken ct) =>
        {
            var (_, refused) = await Guard(id, h, store, "file.push", ct);
            if (refused is not null) { return refused; }
            await log.FinishAsync(id, b.Ok ? TransferState.Completed : TransferState.Failed, null, b.Ok ? null : b.Error, time.GetUtcNow(), ct);
            return TypedResults.Ok();
        }).WithName("PushDone");
    }

    private const string OutboundRoot = "Outbound";

    /// <summary>The library file named by the command's <c>source</c> parameter: <c>Outbound/relative</c> under the configured folder. Returns a reason when push is off or the file is not there.</summary>
    private static (string? File, string? Why) ResolveSource(CommandRecord cmd, FileTransferServerOptions o)
    {
        if (o.OutboundPath.Length == 0) { return (null, "File push is not set up on this server."); }
        if (!PathPolicy.IsSafeTransferName(cmd.Parameters.GetValueOrDefault("source"), out var root, out var relative) || !string.Equals(root, OutboundRoot, StringComparison.Ordinal)) { return (null, "The source must be Outbound/<file>."); }
        var p = PathPolicy.Resolve(o.OutboundPath, relative);
        if (!p.Ok) { return (null, p.Reason); }
        var fi = new FileInfo(p.FullPath!);
        if (!fi.Exists) { return (null, "The library file does not exist."); }
        if (fi.Length > o.MaxFileMegabytes * 1024L * 1024) { return (null, "The library file is over the size limit."); }
        return (p.FullPath, null);
    }

    /// <summary>The id must be a running file.pull command for the calling terminal. Anything else is reported as not found, so ids cannot be probed.</summary>
    private static async Task<(CommandRecord? Command, IResult? Refused)> Guard(Guid id, HttpContext h, ICommandStore store, string type, CancellationToken ct)
    {
        var terminal = h.User.FindFirstValue(IngestEndpoints.TerminalClaim) ?? string.Empty;
        var c = terminal.Length == 0 ? null : await store.GetAsync(id, ct);
        return c is { State: CommandState.Executing } && string.Equals(c.Type, type, StringComparison.Ordinal) && string.Equals(c.TerminalId, terminal, StringComparison.Ordinal) ? (c, null) : (null, ReadEndpoints.NotFound());
    }
}

/// <summary>Closes transfers the agent abandoned so the history does not show them as running forever. Never touches completed or canceled rows.</summary>
public sealed class TransferSweeper(ITransferLog log, FileTransferServerOptions options, TimeProvider time, ILogger<TransferSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = time.GetUtcNow();
                var n = await log.SweepAbandonedAsync(now.AddMinutes(-Math.Max(35, options.AbandonedAfterMinutes)), now, stoppingToken);
                if (n > 0) { logger.LogInformation("{Count} abandoned file transfers were marked failed.", n); }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("The transfer sweep failed: {Type}.", ex.GetType().Name);
            }

            try { await Task.Delay(TimeSpan.FromMinutes(5), time, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
