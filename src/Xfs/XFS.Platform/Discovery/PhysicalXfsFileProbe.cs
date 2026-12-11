using System.Diagnostics;

namespace Atm360.Xfs.Platform.Discovery;

/// <summary>The real file system. Bare names are searched in the extra directories, then PATH.</summary>
public sealed class PhysicalXfsFileProbe : IXfsFileProbe
{
    public string? Resolve(string nameOrPath, IReadOnlyList<string> extraDirectories)
    {
        var expanded = Environment.ExpandEnvironmentVariables(nameOrPath.Trim().Trim('"'));
        if (Path.IsPathRooted(expanded))
        {
            return File.Exists(expanded) ? expanded : null;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in extraDirectories.Concat(path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)))
        {
            try
            {
                var candidate = Path.Combine(dir, expanded);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (ArgumentException)
            {
                // malformed PATH entry
            }
        }

        return null;
    }

    public XfsFileFacts? Describe(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return new XfsFileFacts(path, info.FileVersion, info.CompanyName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
