using Atm360.RemoteOperations;

namespace Atm360.FileTransfer;

public enum TransferDirection : byte
{
    /// <summary>The ATM reads a file and sends it to the server.</summary>
    AtmToServer = 1,

    /// <summary>The ATM receives a file from the server and writes it.</summary>
    ServerToAtm = 2,
}

/// <summary>One approved directory. <see cref="RootId"/> is what requests and the database use; the path stays in policy.</summary>
public sealed record TransferRoot(string RootId, string Path, bool AllowRead, bool AllowWrite, long MaxFileBytes, bool AllowOverwrite = false);

public sealed record PolicyDecision(bool Allowed, string? FullPath = null, string? Reason = null)
{
    public static PolicyDecision No(string reason) => new(false, null, reason);
}

public interface IDiskSpace
{
    long FreeBytes(string path);
}

public sealed class SystemDiskSpace : IDiskSpace
{
    public long FreeBytes(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        var drive = new DriveInfo(System.IO.Path.GetPathRoot(full)!);
        return drive.AvailableFreeSpace;
    }
}

/// <summary>
/// What a transfer may touch. The agent holds its own copy of this policy and applies it again to every request, so the web tier is never the only control.
/// Refuses: unknown roots, the wrong direction for a root, any path that <see cref="PathPolicy"/> refuses, files over the size limit, too little free space,
/// executable file types unless explicitly approved, and overwrites unless the root allows them and this request was approved for it.
/// A transferred file is never executed by this code.
/// </summary>
public sealed class TransferPolicy(IEnumerable<TransferRoot> roots, long minFreeBytes = 256L * 1024 * 1024, IDiskSpace? disk = null)
{
    private readonly Dictionary<string, TransferRoot> _roots = roots.ToDictionary(r => r.RootId, StringComparer.Ordinal);
    private readonly IDiskSpace _disk = disk ?? new SystemDiskSpace();

    public TransferRoot? Find(string? rootId) => rootId is not null && _roots.TryGetValue(rootId, out var r) ? r : null;

    public PolicyDecision Authorize(string rootId, string relativeName, TransferDirection direction, long size, bool overwriteApproved = false, bool executableApproved = false)
    {
        var root = Find(rootId);
        if (root is null)
        {
            return PolicyDecision.No("The root is not approved.");
        }

        if (direction == TransferDirection.AtmToServer ? !root.AllowRead : !root.AllowWrite)
        {
            return PolicyDecision.No("This root does not allow that direction.");
        }

        var p = PathPolicy.Resolve(root.Path, relativeName);
        if (!p.Ok)
        {
            return PolicyDecision.No(p.Reason!);
        }

        if (size < 0 || size > root.MaxFileBytes)
        {
            return PolicyDecision.No("The file is over the size limit for this root.");
        }

        if (direction == TransferDirection.ServerToAtm)
        {
            if (PathPolicy.IsExecutable(relativeName) && !executableApproved)
            {
                return PolicyDecision.No("Executable file types need explicit approval.");
            }

            if (File.Exists(p.FullPath) && !(root.AllowOverwrite && overwriteApproved))
            {
                return PolicyDecision.No("The file exists and overwriting is not approved.");
            }

            string free;
            try
            {
                free = _disk.FreeBytes(root.Path) >= size + minFreeBytes ? string.Empty : "There is not enough free disk space.";
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                free = "Free disk space could not be checked.";
            }

            if (free.Length > 0)
            {
                return PolicyDecision.No(free);
            }
        }

        return new PolicyDecision(true, p.FullPath);
    }
}
