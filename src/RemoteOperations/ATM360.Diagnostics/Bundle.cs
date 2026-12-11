using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Atm360.Diagnostics;

public sealed record BundleFile(string Path, byte[] Content, string Category);

public sealed record ManifestEntry(string Path, long Size, string Sha256, string Category);

public sealed record BundleManifest(
    string Schema,
    string TerminalId,
    Guid CommandId,
    Guid CorrelationId,
    string Kind,
    DateTimeOffset CreatedUtc,
    IReadOnlyList<ManifestEntry> Files,
    int Redactions,
    IReadOnlyList<string> Notes);

public sealed record BuiltBundle(byte[] Zip, BundleManifest Manifest, byte[] ManifestJson, string ZipSha256);

/// <summary>Builds the ZIP: the collected files, a manifest with the SHA-256 of each, and nothing else. Names are made safe, sizes are capped, and files are compressed.</summary>
public static class BundleBuilder
{
    public const string ManifestName = "manifest.json";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static BuiltBundle Build(string terminalId, Guid commandId, Guid correlationId, string kind, DateTimeOffset now, IEnumerable<BundleFile> files, int redactions,
        long maxBytes, IEnumerable<string>? notes = null)
    {
        var entries = new List<ManifestEntry>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ManifestName };
        long total = 0;
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var f in files)
            {
                total += f.Content.Length;
                if (total > maxBytes)
                {
                    throw new InvalidOperationException($"The bundle would exceed the {maxBytes / (1024 * 1024)} MB limit.");
                }

                var name = Unique(SafeName(f.Path), used);
                var e = zip.CreateEntry(name, CompressionLevel.Optimal);
                e.LastWriteTime = now;
                using (var s = e.Open())
                {
                    s.Write(f.Content);
                }

                entries.Add(new ManifestEntry(name, f.Content.Length, Convert.ToHexString(SHA256.HashData(f.Content)).ToLowerInvariant(), f.Category));
            }

            var manifest = new BundleManifest("atm360.bundle.v1", terminalId, commandId, correlationId, kind, now, entries, redactions, [.. notes ?? []]);
            var manifestJson = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
            var me = zip.CreateEntry(ManifestName, CompressionLevel.Optimal);
            me.LastWriteTime = now;
            using (var s = me.Open())
            {
                s.Write(manifestJson);
            }

            zip.Dispose();
            var bytes = ms.ToArray();
            return new BuiltBundle(bytes, manifest, manifestJson, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        }
    }

    /// <summary>Checks every file in a received ZIP against its manifest. Returns the problems (empty when the bundle is intact).</summary>
    public static IReadOnlyList<string> Verify(byte[] zipBytes, long maxUncompressedBytes = 2L * 1024 * 1024 * 1024)
    {
        var problems = new List<string>();
        try
        {
            using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
            var manifestEntry = zip.GetEntry(ManifestName);
            if (manifestEntry is null)
            {
                return ["The bundle has no manifest."];
            }

            if (zip.Entries.Sum(e => e.Length) > maxUncompressedBytes)
            {
                return ["The bundle expands to more than the allowed size."];
            }

            BundleManifest? manifest;
            using (var s = manifestEntry.Open())
            {
                manifest = JsonSerializer.Deserialize<BundleManifest>(s, Json);
            }

            if (manifest is null)
            {
                return ["The manifest cannot be read."];
            }

            var listed = manifest.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries.Where(e => e.FullName != ManifestName))
            {
                if (!listed.TryGetValue(entry.FullName, out var m))
                {
                    problems.Add($"'{entry.FullName}' is not in the manifest.");
                    continue;
                }

                using var s = entry.Open();
                var hash = Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
                if (hash != m.Sha256)
                {
                    problems.Add($"'{entry.FullName}' does not match its hash.");
                }
            }

            problems.AddRange(listed.Keys.Where(k => zip.GetEntry(k) is null).Select(k => $"'{k}' is listed but missing."));
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException)
        {
            problems.Add("The file is not a valid bundle: " + ex.GetType().Name);
        }

        return problems;
    }

    internal static string SafeName(string path)
    {
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p is not ("." or ".."))
            .Select(p => new string(p.Where(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or ' ').ToArray()).Trim())
            .Where(p => p.Length > 0)
            .Select(p => p.Length > 100 ? p[..100] : p);
        var name = string.Join('/', parts);
        return name.Length == 0 ? "file" : name;
    }

    private static string Unique(string name, HashSet<string> used)
    {
        var candidate = name;
        for (var i = 2; !used.Add(candidate); i++)
        {
            var ext = Path.GetExtension(name);
            candidate = name[..^ext.Length] + "-" + i + ext;
        }

        return candidate;
    }
}

/// <summary>Detached signature over the bundle hash, made with the agent's client certificate key, so the server can tell which ATM produced a bundle and that it was not changed on the way.</summary>
public static class PackageSigner
{
    public sealed record Signature(string Algorithm, string CertificateThumbprint, string Value, string SignedHash);

    public static Signature Sign(string zipSha256, System.Security.Cryptography.X509Certificates.X509Certificate2 cert)
    {
        var data = Encoding.ASCII.GetBytes("ATM360-BUNDLE-v1:" + zipSha256);
        using var rsa = cert.GetRSAPrivateKey();
        if (rsa is not null)
        {
            return new Signature("RS256", cert.Thumbprint, Convert.ToBase64String(rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)), zipSha256);
        }

        using var ec = cert.GetECDsaPrivateKey() ?? throw new InvalidOperationException("The certificate has no usable private key.");
        return new Signature("ES256", cert.Thumbprint, Convert.ToBase64String(ec.SignData(data, HashAlgorithmName.SHA256)), zipSha256);
    }

    public static bool Verify(Signature sig, string actualZipSha256, System.Security.Cryptography.X509Certificates.X509Certificate2 cert)
    {
        if (!string.Equals(sig.SignedHash, actualZipSha256, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(sig.CertificateThumbprint, cert.Thumbprint, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var data = Encoding.ASCII.GetBytes("ATM360-BUNDLE-v1:" + actualZipSha256.ToLowerInvariant());
        byte[] sigBytes;
        try
        {
            sigBytes = Convert.FromBase64String(sig.Value);
        }
        catch (FormatException)
        {
            return false;
        }

        return sig.Algorithm switch
        {
            "RS256" => cert.GetRSAPublicKey()?.VerifyData(data, sigBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1) ?? false,
            "ES256" => cert.GetECDsaPublicKey()?.VerifyData(data, sigBytes, HashAlgorithmName.SHA256) ?? false,
            _ => false,
        };
    }
}

/// <summary>Optional encryption of a bundle for storage and transport beyond TLS: a random AES-256-GCM key wrapped with the recipient's RSA public key (OAEP SHA-256).</summary>
public static class BundleProtector
{
    private static readonly byte[] Magic = "A360ENC1"u8.ToArray();

    public static byte[] Protect(byte[] plain, RSA recipient)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[plain.Length];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plain, cipher, tag, Magic);
        }

        var wrapped = recipient.Encrypt(key, RSAEncryptionPadding.OaepSHA256);
        CryptographicOperations.ZeroMemory(key);
        using var ms = new MemoryStream();
        ms.Write(Magic);
        ms.Write(BitConverter.GetBytes((ushort)wrapped.Length));
        ms.Write(wrapped);
        ms.Write(nonce);
        ms.Write(tag);
        ms.Write(cipher);
        return ms.ToArray();
    }

    public static byte[] Unprotect(byte[] protectedBytes, RSA recipientPrivate)
    {
        if (protectedBytes.Length < Magic.Length + 2 + 12 + 16 || !protectedBytes.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            throw new CryptographicException("Not an ATM360 encrypted bundle.");
        }

        var pos = Magic.Length;
        var wl = BitConverter.ToUInt16(protectedBytes, pos);
        pos += 2;
        if (pos + wl + 12 + 16 > protectedBytes.Length)
        {
            throw new CryptographicException("The encrypted bundle is truncated.");
        }

        var key = recipientPrivate.Decrypt(protectedBytes.AsSpan(pos, wl).ToArray(), RSAEncryptionPadding.OaepSHA256);
        pos += wl;
        var nonce = protectedBytes.AsSpan(pos, 12);
        pos += 12;
        var tag = protectedBytes.AsSpan(pos, 16);
        pos += 16;
        var cipher = protectedBytes.AsSpan(pos);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, cipher, tag, plain, Magic);
        CryptographicOperations.ZeroMemory(key);
        return plain;
    }
}
