using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Atm360.Xfs.Platform.Registry;

public enum XfsRegistryViewKind
{
    Native64,
    Wow6432,

    /// <summary>HKEY_USERS\.DEFAULT. Some ProBase images keep XFS\LOGICAL_SERVICES here (confirmed on a DN200V).</summary>
    UsersDefault,

    /// <summary>HKEY_CURRENT_USER.</summary>
    CurrentUser,
}

/// <summary>Read-only registry access. The interface has no write members by design; the platform never changes ATM configuration.</summary>
public interface IXfsRegistryReader
{
    bool KeyExists(XfsRegistryViewKind view, string keyPath);

    IReadOnlyList<string> SubKeyNames(XfsRegistryViewKind view, string keyPath);

    IReadOnlyDictionary<string, string> Values(XfsRegistryViewKind view, string keyPath);
}

/// <summary>HKLM (either view), HKEY_USERS\.DEFAULT and HKCU, opened read-only.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsXfsRegistryReader : IXfsRegistryReader
{
    public bool KeyExists(XfsRegistryViewKind view, string keyPath)
    {
        using var key = Open(view, keyPath);
        return key is not null;
    }

    public IReadOnlyList<string> SubKeyNames(XfsRegistryViewKind view, string keyPath)
    {
        using var key = Open(view, keyPath);
        return key?.GetSubKeyNames() ?? [];
    }

    public IReadOnlyDictionary<string, string> Values(XfsRegistryViewKind view, string keyPath)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var key = Open(view, keyPath);
        if (key is null)
        {
            return result;
        }

        foreach (var name in key.GetValueNames())
        {
            var value = key.GetValue(name);
            result[name] = value switch
            {
                null => string.Empty,
                string[] many => string.Join(";", many),
                byte[] bytes => Convert.ToHexString(bytes),
                _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            };
        }

        return result;
    }

    private static RegistryKey? Open(XfsRegistryViewKind view, string keyPath)
    {
        try
        {
            var (hive, regView) = view switch
            {
                XfsRegistryViewKind.Native64 => (RegistryHive.LocalMachine, RegistryView.Registry64),
                XfsRegistryViewKind.Wow6432 => (RegistryHive.LocalMachine, RegistryView.Registry32),
                XfsRegistryViewKind.UsersDefault => (RegistryHive.Users, RegistryView.Registry64),
                _ => (RegistryHive.CurrentUser, RegistryView.Registry64),
            };
            using var baseKey = RegistryKey.OpenBaseKey(hive, regView);
            return baseKey.OpenSubKey(view == XfsRegistryViewKind.UsersDefault ? @".DEFAULT\" + keyPath : keyPath, writable: false);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}

/// <summary>In-memory registry for tests and for offline analysis of an exported configuration.</summary>
public sealed class InMemoryXfsRegistry : IXfsRegistryReader
{
    private readonly Dictionary<(XfsRegistryViewKind, string), Dictionary<string, string>> _keys = [];

    private static string Norm(string path) => path.Trim('\\').ToUpperInvariant();

    public InMemoryXfsRegistry Set(XfsRegistryViewKind view, string keyPath, IDictionary<string, string>? values = null)
    {
        var parts = keyPath.Trim('\\').Split('\\');
        for (var i = 1; i <= parts.Length; i++)
        {
            var p = Norm(string.Join('\\', parts.Take(i)));
            if (!_keys.ContainsKey((view, p)))
            {
                _keys[(view, p)] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        if (values is not null)
        {
            foreach (var (k, v) in values)
            {
                _keys[(view, Norm(keyPath))][k] = v;
            }
        }

        _originalNames[(view, Norm(keyPath))] = parts[^1];
        return this;
    }

    private readonly Dictionary<(XfsRegistryViewKind, string), string> _originalNames = [];

    public bool KeyExists(XfsRegistryViewKind view, string keyPath) => _keys.ContainsKey((view, Norm(keyPath)));

    public IReadOnlyList<string> SubKeyNames(XfsRegistryViewKind view, string keyPath)
    {
        var prefix = Norm(keyPath) + "\\";
        return [.. _keys.Keys
            .Where(k => k.Item1 == view && k.Item2.StartsWith(prefix, StringComparison.Ordinal) && !k.Item2[prefix.Length..].Contains('\\', StringComparison.Ordinal))
            .Select(k => _originalNames.TryGetValue(k, out var n) ? n : k.Item2[prefix.Length..])];
    }

    public IReadOnlyDictionary<string, string> Values(XfsRegistryViewKind view, string keyPath) =>
        _keys.TryGetValue((view, Norm(keyPath)), out var v) ? v : new Dictionary<string, string>();
}
