using Atm360.Xfs.Platform.Configuration;
using Atm360.Xfs.Platform.Discovery;

namespace Atm360.XfsExplorer.Diagnostics;

/// <summary>Adapts the Explorer's file probe to the shared platform's.</summary>
public sealed class FileProbeAdapter(IFileProbe inner) : IXfsFileProbe
{
    public string? Resolve(string nameOrPath, IReadOnlyList<string> extraDirectories) => inner.Resolve(nameOrPath, extraDirectories);

    public XfsFileFacts? Describe(string path) => inner.Describe(path) is { } f ? new XfsFileFacts(f.Path, f.FileVersion, f.Company) : null;
}

/// <summary>Supplies fixed vendor hints (registry provider and DLL names) to the shared discovery.</summary>
public sealed class ListHintSource(IEnumerable<string?> hints) : IXfsVendorHintSource
{
    public IEnumerable<string?> Hints() => hints;
}

/// <summary>
/// Finds the XFS manager DLL the Explorer should load. The search itself lives in the shared platform
/// (<see cref="XfsEnvironmentDiscovery"/>), so the Explorer and the Agent use one order.
/// </summary>
public static class XfsManagerLocator
{
    public const string EnvironmentVariable = XfsEnvironmentDiscovery.DllEnvironmentVariable;

    public static string? Find(IFileProbe files, string? explicitPath, string? systemDir, string? sysWow64Dir)
    {
        var options = new XfsPlatformOptions { DllPath = explicitPath };
        var dirs = new XfsMachineDirectories(systemDir ?? string.Empty, sysWow64Dir);
        return new XfsEnvironmentDiscovery(options, new FileProbeAdapter(files), dirs).Discover(refresh: true).DllPath;
    }
}
