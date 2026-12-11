using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using Atm360.Diagnostics;
using Atm360.RemoteOperations;

namespace Atm360.CommandGateway;

public sealed record BundleMeta(
    string Id,
    string TerminalId,
    Guid CommandId,
    Guid CorrelationId,
    string Kind,
    string Format,
    string FileName,
    string ContentType,
    string Sha256,
    long SizeBytes,
    DateTimeOffset ReceivedUtc,
    bool Encrypted,
    string SignatureState,
    string ContentState,
    bool LegalHold,
    IReadOnlyList<CustodyEntry> Custody);

public sealed record IntakeRequest(
    string TerminalId,
    Guid CommandId,
    string Kind,
    string Format,
    string FileName,
    string ContentType,
    string Sha256,
    bool Encrypted,
    PackageSigner.Signature? Signature,
    IReadOnlyList<CustodyEntry> Custody,
    Guid CorrelationId = default);

public sealed record IntakeResult(bool Ok, int Status, string? Message, BundleMeta? Bundle = null)
{
    public static IntakeResult Fail(int status, string message) => new(false, status, message);
}

/// <summary>Bundles on disk: one file and one metadata file each, under a folder per terminal. Metadata carries the chain of custody and is rewritten atomically.</summary>
public sealed partial class FileEvidenceStore(string root, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);

    [GeneratedRegex(@"^[A-Za-z0-9_\-]{1,32}$")]
    private static partial Regex SafeTerminal();

    public static bool IsSafeTerminal(string terminalId) => SafeTerminal().IsMatch(terminalId);

    private string Dir(string terminalId) => Path.Combine(root, terminalId);

    public async Task<BundleMeta> SaveAsync(Stream body, IntakeRequest req, long maxBytes, string signatureState, Func<byte[], string> contentCheck, CancellationToken ct)
    {
        if (!IsSafeTerminal(req.TerminalId))
        {
            throw new InvalidOperationException("The terminal id cannot be used as a folder name.");
        }

        Directory.CreateDirectory(Dir(req.TerminalId));
        var incoming = Path.Combine(root, ".incoming");
        Directory.CreateDirectory(incoming);
        var tmp = Path.Combine(incoming, Guid.NewGuid().ToString("N"));
        try
        {
            long size = 0;
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                var buf = new byte[81920];
                int n;
                while ((n = await body.ReadAsync(buf, ct)) > 0)
                {
                    size += n;
                    if (size > maxBytes)
                    {
                        throw new InvalidDataException($"The upload exceeds {maxBytes / (1024 * 1024)} MB.");
                    }

                    sha.AppendData(buf, 0, n);
                    await fs.WriteAsync(buf.AsMemory(0, n), ct);
                }
            }

            var actual = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actual, req.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The upload does not match its declared SHA-256.");
            }

            var contentState = contentCheck(await File.ReadAllBytesAsync(tmp, ct));
            var id = Guid.NewGuid().ToString("N");
            var now = time.GetUtcNow();
            IReadOnlyList<CustodyEntry> chain = req.Custody;
            chain = CustodyChain.Append(chain, now, CustodyEvent.Uploaded, "agent:" + req.TerminalId, actual, null);
            chain = CustodyChain.Append(chain, now, CustodyEvent.Received, "gateway", actual, $"size={size}");
            chain = CustodyChain.Append(chain, now, CustodyEvent.Verified, "gateway", actual, $"signature={signatureState}; content={contentState}");
            var meta = new BundleMeta(id, req.TerminalId, req.CommandId, req.CorrelationId, req.Kind, req.Format, SafeFileName(req.FileName), req.ContentType, actual, size, now, req.Encrypted, signatureState, contentState, false, chain);
            await _gate.WaitAsync(ct);
            try
            {
                File.Move(tmp, Path.Combine(Dir(req.TerminalId), id + ".bin"));
                await WriteMetaAsync(meta, ct);
            }
            finally
            {
                _gate.Release();
            }

            return meta;
        }
        finally
        {
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }
        }
    }

    public async Task<IReadOnlyList<BundleMeta>> ListAsync(string? terminalId, int take, CancellationToken ct)
    {
        var list = new List<BundleMeta>();
        if (!Directory.Exists(root))
        {
            return list;
        }

        foreach (var dir in Directory.EnumerateDirectories(root).Where(d => !Path.GetFileName(d).StartsWith('.') && (terminalId is null || Path.GetFileName(d) == terminalId)))
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
            {
                var m = await ReadMetaAsync(f, ct);
                if (m is not null)
                {
                    list.Add(m);
                }
            }
        }

        return [.. list.OrderByDescending(m => m.ReceivedUtc).Take(Math.Clamp(take, 1, 500))];
    }

    public async Task<BundleMeta?> GetAsync(string id, CancellationToken ct) => (await ListAsync(null, 500, ct)).FirstOrDefault(m => m.Id == id);

    /// <summary>Opens a bundle for download and records the access in its chain of custody first.</summary>
    public async Task<(BundleMeta Meta, Stream Content)?> OpenAsync(string id, string actor, CancellationToken ct)
    {
        var m = await GetAsync(id, ct);
        if (m is null)
        {
            return null;
        }

        var updated = m with { Custody = CustodyChain.Append(m.Custody, time.GetUtcNow(), CustodyEvent.Accessed, actor, m.Sha256, null) };
        await _gate.WaitAsync(ct);
        try
        {
            await WriteMetaAsync(updated, ct);
        }
        finally
        {
            _gate.Release();
        }

        return (updated, new FileStream(Path.Combine(Dir(m.TerminalId), id + ".bin"), FileMode.Open, FileAccess.Read, FileShare.Read));
    }

    public async Task<bool> SetLegalHoldAsync(string id, bool hold, CancellationToken ct)
    {
        var m = await GetAsync(id, ct);
        if (m is null)
        {
            return false;
        }

        await _gate.WaitAsync(ct);
        try
        {
            await WriteMetaAsync(m with { LegalHold = hold }, ct);
        }
        finally
        {
            _gate.Release();
        }

        return true;
    }

    /// <summary>Deletes bundles the retention policy selects. Returns the ids deleted. Each deletion is returned so the caller can audit it.</summary>
    public async Task<IReadOnlyList<BundleMeta>> PurgeAsync(RetentionPolicy policy, CancellationToken ct)
    {
        var all = await ListAsync(null, 500, ct);
        var doomed = policy.SelectForDeletion(all.Select(m => new StoredBundleInfo(m.Id, m.TerminalId, m.ReceivedUtc, m.SizeBytes, m.LegalHold)), time.GetUtcNow()).Select(d => d.Id).ToHashSet();
        var deleted = new List<BundleMeta>();
        await _gate.WaitAsync(ct);
        try
        {
            foreach (var m in all.Where(m => doomed.Contains(m.Id)))
            {
                File.Delete(Path.Combine(Dir(m.TerminalId), m.Id + ".bin"));
                File.Delete(Path.Combine(Dir(m.TerminalId), m.Id + ".json"));
                deleted.Add(m);
            }
        }
        finally
        {
            _gate.Release();
        }

        return deleted;
    }

    private async Task WriteMetaAsync(BundleMeta m, CancellationToken ct)
    {
        var path = Path.Combine(Dir(m.TerminalId), m.Id + ".json");
        var tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(m, Json), ct);
        File.Move(tmp, path, overwrite: true);
    }

    private static async Task<BundleMeta?> ReadMetaAsync(string path, CancellationToken ct)
    {
        try
        {
            return JsonSerializer.Deserialize<BundleMeta>(await File.ReadAllTextAsync(path, ct), Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string SafeFileName(string name)
    {
        var n = new string(Path.GetFileName(name).Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_').ToArray());
        return n.Length == 0 ? "bundle.bin" : n[..Math.Min(n.Length, 120)];
    }
}

/// <summary>Accepts a bundle from an agent: the command must be this terminal's and still running, the size and hash must match, the signature must be the sending certificate's, a plain ZIP must pass its manifest check, and the custody chain the agent started must be intact.</summary>
public sealed class EvidenceIntake(FileEvidenceStore store, ICommandStore commands, RemoteOperationsOptions options, ICommandAuditService audit)
{
    public async Task<IntakeResult> ReceiveAsync(IntakeRequest req, X509Certificate2? clientCertificate, Stream body, CancellationToken ct)
    {
        var cmd = await commands.GetAsync(req.CommandId, ct);
        if (cmd is null || !string.Equals(cmd.TerminalId, req.TerminalId, StringComparison.Ordinal))
        {
            return IntakeResult.Fail(404, "Command not found.");
        }

        if (cmd.State is not (CommandState.Accepted or CommandState.Executing))
        {
            return IntakeResult.Fail(409, "The command is not running, so it cannot deliver a bundle.");
        }

        if (!FileEvidenceStore.IsSafeTerminal(req.TerminalId) || req.Sha256.Length != 64 || !req.Sha256.All(Uri.IsHexDigit))
        {
            return IntakeResult.Fail(400, "The upload headers are not valid.");
        }

        if (req.Custody.Count > 0 && (CustodyChain.FirstBroken(req.Custody) is not null || !string.Equals(req.Custody[0].BundleSha256, req.Sha256, StringComparison.OrdinalIgnoreCase)))
        {
            return await RefuseAsync(cmd, "The chain of custody is broken or belongs to another file.", ct);
        }

        var signatureState = "None";
        if (req.Signature is not null && clientCertificate is not null)
        {
            signatureState = PackageSigner.Verify(req.Signature, req.Sha256, clientCertificate) ? "Valid" : "Invalid";
        }

        if (signatureState != "Valid" && options.RequireSignedBundles)
        {
            return await RefuseAsync(cmd, $"The bundle signature is {signatureState.ToLowerInvariant()}.", ct);
        }

        try
        {
            var meta = await store.SaveAsync(body, req with { CorrelationId = cmd.CorrelationId }, options.MaxBundleMegabytes * 1024L * 1024, signatureState, bytes =>
            {
                if (req.Encrypted || req.Format != "zip")
                {
                    return req.Encrypted ? "EncryptedNotChecked" : "NotApplicable";
                }

                var problems = BundleBuilder.Verify(bytes);
                return problems.Count == 0 ? "Verified" : throw new InvalidDataException("Bundle check failed: " + problems[0]);
            }, ct);
            await audit.AppendAsync(new AuditEntry("EvidenceReceived", "agent:" + req.TerminalId, "Agent", cmd.CorrelationId, cmd.Id, req.TerminalId,
                $"bundle={meta.Id}; kind={req.Kind}; size={meta.SizeBytes}; sha256={meta.Sha256}; signature={signatureState}"), ct);
            return new IntakeResult(true, 201, null, meta);
        }
        catch (InvalidDataException ex)
        {
            return await RefuseAsync(cmd, ex.Message, ct);
        }
    }

    private async Task<IntakeResult> RefuseAsync(CommandRecord cmd, string why, CancellationToken ct)
    {
        await audit.AppendAsync(new AuditEntry("EvidenceRefused", "agent:" + cmd.TerminalId, "Agent", cmd.CorrelationId, cmd.Id, cmd.TerminalId, why), ct);
        return IntakeResult.Fail(422, why);
    }
}
