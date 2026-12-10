namespace Atm360.XfsExplorer.Diagnostics;

/// <summary>
/// Finds the XFS manager DLL the Explorer should load. ProBase installs msxfs.dll under C:\ProBase\bin on some images
/// rather than in SysWOW64, so the default Windows search order alone is not enough.
/// </summary>
public static class XfsManagerLocator
{
    public const string EnvironmentVariable = "ATM360_XFS_DLL";

    /// <summary>Order: explicit override, environment variable, system locations, known vendor folders, PATH.</summary>
    public static string? Find(IFileProbe files, string? explicitPath, string? systemDir, string? sysWow64Dir)
    {
        var candidates = new List<string?> { explicitPath, Environment.GetEnvironmentVariable(EnvironmentVariable) };
        if (sysWow64Dir is not null)
        {
            candidates.Add(Path.Combine(sysWow64Dir, "msxfs.dll"));
        }

        if (systemDir is not null)
        {
            candidates.Add(Path.Combine(systemDir, "msxfs.dll"));
        }

        candidates.Add(@"C:\ProBase\bin\msxfs.dll");
        candidates.Add("msxfs.dll");
        return candidates.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => files.Resolve(c!, [])).FirstOrDefault(r => r is not null);
    }
}
