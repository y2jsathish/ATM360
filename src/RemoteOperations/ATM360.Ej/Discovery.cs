using System.IO.Enumeration;
using System.Security.Cryptography;
using Atm360.RemoteOperations;

namespace Atm360.Ej;

/// <summary>Lists EJ files under the approved roots. Never recurses, never follows links, never opens a file for writing.</summary>
public sealed class EjDiscovery(EjProfile profile)
{
    public IReadOnlyList<EjFileInfo> Discover()
    {
        var found = new List<EjFileInfo>();
        foreach (var root in profile.Roots)
        {
            if (!Directory.Exists(root.Path) || new DirectoryInfo(root.Path).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            foreach (var path in Directory.EnumerateFiles(root.Path))
            {
                var name = Path.GetFileName(path);
                if (!FileSystemName.MatchesSimpleExpression(root.Pattern, name, ignoreCase: true) || !PathPolicy.Resolve(root.Path, name).Ok)
                {
                    continue;
                }

                var fi = new FileInfo(path);
                if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                found.Add(new EjFileInfo(new EjSource(root.RootId, name), fi.Length, fi.CreationTimeUtc, fi.LastWriteTimeUtc));
            }
        }

        return [.. found.OrderBy(f => f.Source.Key, StringComparer.Ordinal)];
    }

    public string? PathOf(EjSource s)
    {
        var root = profile.Roots.FirstOrDefault(r => r.RootId == s.RootId);
        return root is null ? null : PathPolicy.Resolve(root.Path, s.Name) is { Ok: true } p ? p.FullPath : null;
    }

    /// <summary>Hash of the first <paramref name="length"/> bytes. A file that was replaced under the same name starts with different bytes, which is how rotation is told from growth.</summary>
    public static string PrefixHash(string path, int length)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buf = new byte[length];
        fs.ReadExactly(buf);
        return Convert.ToHexString(SHA256.HashData(buf)).ToLowerInvariant();
    }

    /// <summary>True when the file has not changed for the quiet period, so its last record can be taken even without a terminator.</summary>
    public bool IsQuiet(EjFileInfo f, DateTimeOffset now) => now - f.ModifiedUtc >= profile.Quiet;
}
