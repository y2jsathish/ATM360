namespace Atm360.RemoteOperations;

public sealed record PathCheck(bool Ok, string? FullPath, string? Reason)
{
    public static PathCheck Fail(string reason) => new(false, null, reason);
}

/// <summary>
/// Decides whether a relative name may be used under a server-defined root. Roots come from signed policy, never from the request.
/// Rejects rooted paths, "..", UNC and device names, alternate data streams, control characters and any component that is a reparse point
/// (symbolic link or junction). The check is repeated by the agent on its own copy of the policy, so the web tier is never the only control.
/// </summary>
public static class PathPolicy
{
    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static readonly IReadOnlySet<string> ExecutableExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".msi", ".ps1", ".psm1", ".bat", ".cmd", ".sys", ".vbs", ".js", ".com", ".scr", ".lnk", ".reg", ".jar", ".hta", ".wsf", ".wsh", ".vbe", ".jse", ".cpl", ".msp", ".pif", ".application",
    };

    public static bool IsExecutable(string name) => ExecutableExtensions.Contains(Path.GetExtension(name));

    /// <summary>
    /// Syntax check for a transfer name <c>RootId/relative/path</c>, run on the server before a request is accepted and again by the agent. It has no folder to resolve against,
    /// so it only refuses what can never be valid: traversal, rooted or UNC names, drive letters, wildcards, control characters, reserved device names and a missing root id.
    /// </summary>
    public static bool IsSafeTransferName(string? name, out string rootId, out string relative)
    {
        rootId = relative = string.Empty;
        if (string.IsNullOrWhiteSpace(name) || name.Length > 260 || name.Contains('\\'))
        {
            return false;
        }

        var slash = name.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash == name.Length - 1)
        {
            return false;
        }

        var id = name[..slash];
        if (id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
        {
            return false;
        }

        var rest = name[(slash + 1)..];
        var probe = Resolve(Path.GetTempPath(), rest);
        if (!probe.Ok)
        {
            return false;
        }

        rootId = id;
        relative = rest;
        return true;
    }

    public static PathCheck Resolve(string root, string? relativeName)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathRooted(root))
        {
            return PathCheck.Fail("The root is not an absolute path.");
        }

        if (string.IsNullOrWhiteSpace(relativeName) || relativeName.Length > 260)
        {
            return PathCheck.Fail("The file name is empty or too long.");
        }

        if (relativeName.Any(char.IsControl) || relativeName.Contains(':') || relativeName.Contains('*') || relativeName.Contains('?') || relativeName.Contains('<') || relativeName.Contains('>') || relativeName.Contains('|') || relativeName.Contains('"'))
        {
            return PathCheck.Fail("The file name has a character that is not allowed.");
        }

        if (relativeName.StartsWith('/') || relativeName.StartsWith('\\') || Path.IsPathRooted(relativeName))
        {
            return PathCheck.Fail("The file name must be relative.");
        }

        var parts = relativeName.Split(['/', '\\']);
        foreach (var part in parts)
        {
            if (part.Length == 0 || part is "." or "..")
            {
                return PathCheck.Fail("The file name has an empty or relative segment.");
            }

            if (part.EndsWith('.') || part.EndsWith(' ') || DeviceNames.Contains(Path.GetFileNameWithoutExtension(part)))
            {
                return PathCheck.Fail("The file name has a reserved segment.");
            }
        }

        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(rootFull, string.Join(Path.DirectorySeparatorChar, parts)));
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            return PathCheck.Fail("The path leaves the approved root.");
        }

        // Every existing component from the root down must be a plain file or directory, not a link.
        var current = rootFull.TrimEnd(Path.DirectorySeparatorChar);
        if (IsReparse(current))
        {
            return PathCheck.Fail("The approved root is a link.");
        }

        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
            if (IsReparse(current))
            {
                return PathCheck.Fail("The path goes through a link.");
            }
        }

        return new PathCheck(true, full, null);
    }

    private static bool IsReparse(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return (info.Exists || Directory.Exists(path)) && info.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (IOException)
        {
            return true;   // cannot tell: refuse
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }
}
