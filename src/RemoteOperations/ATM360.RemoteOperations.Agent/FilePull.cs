using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atm360.FileTransfer;
using Atm360.RemoteOperations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Atm360.RemoteOperations.Agent;

public sealed class TransferRootOptions
{
    public string RootId { get; set; } = string.Empty;

    /// <summary>Absolute local folder. Set by the site; the operator only names a file under it.</summary>
    public string Path { get; set; } = string.Empty;

    public int MaxFileMegabytes { get; set; } = 50;

    /// <summary>Lets <c>file.push</c> write new files here. Off unless the site turns it on for this folder. Overwriting and executable file types are never allowed by this agent.</summary>
    public bool AllowWrite { get; set; }
}

/// <summary>Configuration section "RemoteOperations:Agent:FileTransfer". Off by default. A folder is read-only unless the site sets AllowWrite on it, and even then <c>file.push</c> only creates new, non-executable files.</summary>
public sealed class FileTransferAgentOptions
{
    public const string SectionName = "RemoteOperations:Agent:FileTransfer";

    public bool Enabled { get; set; }

    public List<TransferRootOptions> Roots { get; set; } = [];

    public int ChunkKilobytes { get; set; } = 512;

    public long BytesPerSecond { get; set; }

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (!Enabled) { return e; }
        if (Roots.Count == 0) { e.Add("RemoteOperations:Agent:FileTransfer:Roots must name at least one approved folder."); }
        foreach (var r in Roots)
        {
            if (string.IsNullOrWhiteSpace(r.RootId) || r.RootId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_')) { e.Add($"Transfer root id '{r.RootId}' may contain only letters, digits, '-' and '_'."); }
            if (!System.IO.Path.IsPathRooted(r.Path) || r.Path.StartsWith(@"\\", StringComparison.Ordinal)) { e.Add($"Transfer root '{r.RootId}' needs an absolute local path."); }
            if (r.MaxFileMegabytes is < 1 or > 2000) { e.Add($"Transfer root '{r.RootId}' MaxFileMegabytes must be between 1 and 2000."); }
        }

        if (Roots.Select(r => r.RootId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Roots.Count) { e.Add("Transfer root ids must be unique."); }
        if (ChunkKilobytes is < 16 or > 4096) { e.Add("RemoteOperations:Agent:FileTransfer:ChunkKilobytes must be between 16 and 4096."); }
        return e;
    }
}

/// <summary>Uploads over the agent's mutual-TLS connection. Paths on the server are chosen by the server from the transfer id; nothing here names one.</summary>
public sealed class HttpUploadChannel(Func<HttpClient?> http) : IUploadChannel
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private HttpClient Client() => http() ?? throw new HttpRequestException("The server connection is not available.");

    public async Task<long> BeginAsync(Guid transferId, long size, int chunkSize, string sha256, CancellationToken ct)
    {
        using var res = await Client().PostAsJsonAsync($"api/v1/ingest/transfers/{transferId}/begin", new { size, chunkSize, sha256 }, Json, ct);
        Check(res);
        return (await res.Content.ReadFromJsonAsync<BeginReply>(Json, ct))?.ConfirmedOffset ?? throw new HttpRequestException("The server sent no offset.");
    }

    public async Task<ChunkAck> SendChunkAsync(Guid transferId, long offset, ReadOnlyMemory<byte> data, string chunkSha256, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, $"api/v1/ingest/transfers/{transferId}/chunk") { Content = new ReadOnlyMemoryContent(data) };
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        req.Headers.Add("X-Offset", offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
        req.Headers.Add("X-Chunk-Sha256", chunkSha256);
        using var res = await Client().SendAsync(req, ct);
        Check(res);
        return await res.Content.ReadFromJsonAsync<ChunkAck>(Json, ct) ?? throw new HttpRequestException("The server sent no acknowledgement.");
    }

    public async Task<CompleteResult> CompleteAsync(Guid transferId, CancellationToken ct)
    {
        using var res = await Client().PostAsync($"api/v1/ingest/transfers/{transferId}/complete", null, ct);
        if (res.StatusCode == HttpStatusCode.UnprocessableEntity) { return new CompleteResult(false, "The server could not verify the file hash.", null); }
        Check(res);
        return await res.Content.ReadFromJsonAsync<CompleteResult>(Json, ct) ?? throw new HttpRequestException("The server sent no result.");
    }

    private static void Check(HttpResponseMessage r)
    {
        if (r.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.RequestEntityTooLarge) { throw new InvalidOperationException($"The server refused the transfer: {(int)r.StatusCode}."); }
        if (!r.IsSuccessStatusCode) { throw new HttpRequestException($"The server answered {(int)r.StatusCode}."); }
    }

    private sealed record BeginReply(long ConfirmedOffset);
}

/// <summary>
/// <c>file.pull</c>: copies one file from an approved folder to the server. The root comes from this agent's own policy, the name is checked again here, and the transfer id is the
/// command id, so a resent command resumes instead of starting over.
/// </summary>
public sealed class FilePullHandler(TransferRunner runner, IUploadChannel channel) : ICommandHandler
{
    public string CommandType => "file.pull";

    public async Task<HandlerResult> HandleAsync(HandlerContext context, CancellationToken ct)
    {
        if (!PathPolicy.IsSafeTransferName(context.Parameters.GetValueOrDefault("name"), out var rootId, out var relative))
        {
            return new HandlerResult(false, Error: "The file name is not acceptable.");
        }

        var o = await runner.UploadAsync(context.CommandId, rootId, relative, channel, null, ct);
        return o.Ok
            ? new HandlerResult(true, $"Copied {o.BytesSent:N0} bytes from {rootId} ({o.Retries} retries). Verified by SHA-256.")
            : new HandlerResult(false, Error: o.Error ?? "The transfer failed.");
    }
}

/// <summary>What the agent needs from the server for a push: the size and hash of the library file, and its bytes.</summary>
public interface IPushSource : IDownloadChannel
{
    Task<PushInfo> InfoAsync(Guid transferId, CancellationToken ct);

    Task DoneAsync(Guid transferId, bool ok, string? error, CancellationToken ct);
}

public sealed record PushInfo(long Size, string Sha256);

public sealed class HttpPushSource(Func<HttpClient?> http) : IPushSource
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private HttpClient Client() => http() ?? throw new HttpRequestException("The server connection is not available.");

    public async Task<PushInfo> InfoAsync(Guid transferId, CancellationToken ct)
    {
        using var res = await Client().GetAsync($"api/v1/ingest/transfers/{transferId}/info", ct);
        Check(res);
        return await res.Content.ReadFromJsonAsync<PushInfo>(Json, ct) ?? throw new HttpRequestException("The server sent no file information.");
    }

    public async Task<ReadOnlyMemory<byte>> GetChunkAsync(Guid transferId, long offset, int length, CancellationToken ct)
    {
        using var res = await Client().GetAsync($"api/v1/ingest/transfers/{transferId}/data?offset={offset}&length={length}", ct);
        Check(res);
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task DoneAsync(Guid transferId, bool ok, string? error, CancellationToken ct)
    {
        using var res = await Client().PostAsJsonAsync($"api/v1/ingest/transfers/{transferId}/done", new { ok, error }, Json, ct);
        Check(res);
    }

    private static void Check(HttpResponseMessage r)
    {
        if (r.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.RequestEntityTooLarge) { throw new InvalidOperationException($"The server refused the transfer: {(int)r.StatusCode}."); }
        if (!r.IsSuccessStatusCode) { throw new HttpRequestException($"The server answered {(int)r.StatusCode}."); }
    }
}

/// <summary>
/// <c>file.push</c>: writes one new file into an approved folder. The rules are fixed here and are not parameters: no overwrite, no executable or script file types, the folder must allow
/// writing in this agent's own policy, and the content must hash to exactly the SHA-256 the approvers saw. The server's file is checked against that hash before the first byte is sent.
/// </summary>
public sealed class FilePushHandler(TransferRunner runner, IPushSource source) : ICommandHandler
{
    public string CommandType => "file.push";

    public async Task<HandlerResult> HandleAsync(HandlerContext context, CancellationToken ct)
    {
        if (!PathPolicy.IsSafeTransferName(context.Parameters.GetValueOrDefault("name"), out var rootId, out var relative))
        {
            return new HandlerResult(false, Error: "The target file name is not acceptable.");
        }

        var approved = context.Parameters.GetValueOrDefault("sha256", string.Empty).ToLowerInvariant();
        if (approved.Length != 64 || !approved.All(Uri.IsHexDigit))
        {
            return new HandlerResult(false, Error: "The approved hash is missing or not valid.");
        }

        PushInfo info;
        try
        {
            info = await source.InfoAsync(context.CommandId, ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
            return new HandlerResult(false, Error: "The server could not provide the file: " + ex.Message);
        }

        if (!string.Equals(info.Sha256, approved, StringComparison.OrdinalIgnoreCase))
        {
            return await Fail(context.CommandId, "The server's file does not match the approved hash. Nothing was written.", ct);
        }

        var o = await runner.DownloadAsync(context.CommandId, rootId, relative, info.Size, approved, false, false, source, null, ct);
        await Report(context.CommandId, o.Ok, o.Error, ct);
        return o.Ok
            ? new HandlerResult(true, $"Wrote {o.BytesSent:N0} bytes to {rootId}. Verified by SHA-256 against the approved hash.")
            : new HandlerResult(false, Error: o.Error ?? "The transfer failed.");
    }

    private async Task<HandlerResult> Fail(Guid id, string error, CancellationToken ct)
    {
        await Report(id, false, error, ct);
        return new HandlerResult(false, Error: error);
    }

    private async Task Report(Guid id, bool ok, string? error, CancellationToken ct)
    {
        try { await source.DoneAsync(id, ok, error, ct); }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException) { /* the command result still reports the outcome */ }
    }
}

public static class FilePullRegistration
{
    internal static bool Add(IServiceCollection services, IConfiguration configuration)
    {
        var o = new FileTransferAgentOptions();
        configuration.GetSection(FileTransferAgentOptions.SectionName).Bind(o);
        if (!o.Enabled) { return false; }
        var errors = o.Validate();
        if (errors.Count > 0) { throw new InvalidOperationException("Invalid RemoteOperations:Agent:FileTransfer configuration: " + string.Join(" ", errors)); }

        services.AddSingleton(new TransferPolicy(o.Roots.Select(r => new TransferRoot(r.RootId, r.Path, AllowRead: true, AllowWrite: r.AllowWrite, r.MaxFileMegabytes * 1024L * 1024))));
        services.AddSingleton(sp => new TransferRunner(sp.GetRequiredService<TransferPolicy>(), new TransferOptions { ChunkSize = o.ChunkKilobytes * 1024, BytesPerSecond = o.BytesPerSecond, Time = sp.GetRequiredService<TimeProvider>() }));
        services.AddSingleton<IUploadChannel>(sp => new HttpUploadChannel(() => sp.GetRequiredService<AgentConnection>().Http));
        services.AddSingleton<ICommandHandler>(sp => new FilePullHandler(sp.GetRequiredService<TransferRunner>(), sp.GetRequiredService<IUploadChannel>()));
        if (o.Roots.Any(r => r.AllowWrite))
        {
            services.AddSingleton<IPushSource>(sp => new HttpPushSource(() => sp.GetRequiredService<AgentConnection>().Http));
            services.AddSingleton<ICommandHandler>(sp => new FilePushHandler(sp.GetRequiredService<TransferRunner>(), sp.GetRequiredService<IPushSource>()));
        }

        return true;
    }
}
