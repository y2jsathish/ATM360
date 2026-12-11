using Atm360.Xfs.Platform.Registry;
using Atm360.XfsExplorer.Core;

namespace Atm360.XfsExplorer.Diagnostics;

/// <summary>
/// Explorer view of the CEN/XFS registry. Reading is done by the shared <see cref="XfsRegistryCatalog"/> (one reader for the whole platform);
/// this class only adds the Explorer's device-class parsing for the report model.
/// </summary>
public sealed class XfsRegistryScanner(IXfsRegistryReader registry, IFileProbe files)
{
    public IReadOnlyList<XfsRegistryView> Scan(IEnumerable<string>? dllSearchDirectories = null) =>
    [
        .. new XfsRegistryCatalog(registry, new FileProbeAdapter(files)).Scan(dllSearchDirectories).Select(v => new XfsRegistryView(
            v.Hive, v.View, v.KeyPresent,
            [.. v.LogicalServices.Select(ToService)],
            [.. v.Providers.Select(p => new ServiceProviderInfo(p.Name, p.DllName, p.Vendor, p.Version, p.FullPath, p.DllFound))])),
    ];

    private static LogicalServiceInfo ToService(XfsLogicalServiceEntry s)
    {
        var cls = DeviceClasses.Parse(s.ClassText);
        if (cls == DeviceClassId.Unknown)
        {
            cls = DeviceClasses.Parse(s.LogicalName);
        }

        return new LogicalServiceInfo(s.LogicalName, cls, s.ClassText, s.ProviderName, s.ProviderDll, s.ProviderVersion, s.DeviceName);
    }
}
