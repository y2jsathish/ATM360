using System.Security.Cryptography;

namespace Atm360.Ej;

/// <summary>Wraps and unwraps a small secret. The DPAPI implementation binds it to this machine; tests use a fake.</summary>
public interface IKeyProtector
{
    byte[] Protect(byte[] data);

    byte[]? Unprotect(byte[] data);
}

public sealed class DpapiKeyProtector : IKeyProtector
{
    private static readonly byte[] Entropy = "ATM360.EJ.v1"u8.ToArray();

    public byte[] Protect(byte[] data)
    {
        if (!OperatingSystem.IsWindows()) { throw new PlatformNotSupportedException("DPAPI key custody needs Windows."); }
        return ProtectedData.Protect(data, Entropy, DataProtectionScope.LocalMachine);
    }

    public byte[]? Unprotect(byte[] data)
    {
        if (!OperatingSystem.IsWindows()) { throw new PlatformNotSupportedException("DPAPI key custody needs Windows."); }
        try { return ProtectedData.Unprotect(data, Entropy, DataProtectionScope.LocalMachine); }
        catch (CryptographicException) { return null; }
    }
}

/// <summary>
/// Key files under a directory the server owns, one file per key id, each protected by <see cref="IKeyProtector"/>. A missing current key is created once; a key that
/// cannot be unwrapped (wrong machine, tampering) is reported as absent and never replaced, so old blobs are not silently orphaned by a new key.
/// </summary>
public sealed class ProtectedFileKeyProvider : IEjKeyProvider
{
    private readonly string _dir;
    private readonly IKeyProtector _protector;
    private readonly Dictionary<string, byte[]> _cache = [];
    private readonly Lock _gate = new();

    public ProtectedFileKeyProvider(string directory, IKeyProtector protector, string currentKeyId)
    {
        if (string.IsNullOrWhiteSpace(currentKeyId) || currentKeyId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_')) { throw new ArgumentException("Key id may contain only letters, digits, '-' and '_'.", nameof(currentKeyId)); }
        _dir = directory;
        _protector = protector;
        CurrentKeyId = currentKeyId;
        Directory.CreateDirectory(directory);
        if (!File.Exists(PathFor(currentKeyId)))
        {
            var key = RandomNumberGenerator.GetBytes(32);
            var tmp = PathFor(currentKeyId) + ".tmp";
            File.WriteAllBytes(tmp, _protector.Protect(key));
            File.Move(tmp, PathFor(currentKeyId), false);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public string CurrentKeyId { get; }

    private string PathFor(string id) => Path.Combine(_dir, id + ".ejkey");

    public byte[]? GetKey(string keyId)
    {
        if (keyId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_')) { return null; }
        lock (_gate)
        {
            if (_cache.TryGetValue(keyId, out var k)) { return k; }
            var p = PathFor(keyId);
            if (!File.Exists(p)) { return null; }
            var key = _protector.Unprotect(File.ReadAllBytes(p));
            if (key is { Length: 32 }) { _cache[keyId] = key; return key; }
            return null;
        }
    }
}
