using Atm360.XfsExplorer.Core;

namespace Atm360.XfsExplorer.Diagnostics;

/// <summary>
/// Reads the CEN/XFS configuration tree (<c>HKLM\SOFTWARE\XFS</c> and <c>HKLM\SOFTWARE\WOW6432Node\XFS</c>): LOGICAL_SERVICES and
/// SERVICE_PROVIDERS. The standard key and value names are used; value-name spellings vary between vendors, so lookups accept several
/// candidates [verify on each vendor's machine] and every raw value is kept in the report.
/// </summary>
public sealed class XfsRegistryScanner(IRegistryReader registry, IFileProbe files)
{
    public const string XfsRoot = @"SOFTWARE\XFS";
    public const string UserRoot = "XFS";
    public const string XfsRootWow = @"SOFTWARE\WOW6432Node\XFS";

    private static readonly string[] ClassNames = ["class", "Class", "device_class"];
    private static readonly string[] ProviderNames = ["provider", "Provider", "service_provider"];
    private static readonly string[] DllNames = ["dllname", "DllName", "dll", "path"];
    private static readonly string[] VendorNames = ["vendor_name", "VendorName", "vendor"];
    private static readonly string[] VersionNames = ["version", "Version", "spi_version", "SPIVersion"];
    private static readonly string[] DeviceNames = ["device", "Device", "devicename", "DeviceName", "name"];

    public IReadOnlyList<XfsRegistryView> Scan(IEnumerable<string>? dllSearchDirectories = null)
    {
        var dirs = dllSearchDirectories?.ToList() ?? [];
        XfsRegistryView[] views =
        [
            ScanOne(RegistryViewKind.Native64, @"HKLM\SOFTWARE\XFS", XfsRoot, dirs),
            ScanOne(RegistryViewKind.Wow6432, @"HKLM\SOFTWARE\WOW6432Node\XFS (32-bit view)", XfsRoot, dirs),
            ScanOne(RegistryViewKind.UsersDefault, @"HKU\.DEFAULT\XFS", UserRoot, dirs),
            ScanOne(RegistryViewKind.CurrentUser, @"HKCU\XFS", UserRoot, dirs),
        ];

        // Logical services kept under a user hive have no SERVICE_PROVIDERS beside them: link to the providers found in HKLM.
        var allProviders = views.SelectMany(v => v.Providers).ToList();
        return
        [
            .. views.Select(v => v with
            {
                LogicalServices =
                [
                    .. v.LogicalServices.Select(s => s.ProviderDll is not null || allProviders.FirstOrDefault(p => string.Equals(p.Name, s.ProviderName, StringComparison.OrdinalIgnoreCase)) is not { } p
                        ? s
                        : s with { ProviderDll = p.DllName, ProviderVersion = p.Version }),
                ],
            }),
        ];
    }

    private XfsRegistryView ScanOne(RegistryViewKind view, string label, string root, List<string> dirs)
    {
        var viewName = view switch
        {
            RegistryViewKind.Native64 => "64-bit",
            RegistryViewKind.Wow6432 => "32-bit",
            RegistryViewKind.UsersDefault => "HKU .DEFAULT",
            _ => "HKCU",
        };
        if (!registry.KeyExists(view, root))
        {
            return new XfsRegistryView(label, viewName, false, [], []);
        }

        var providers = new List<ServiceProviderInfo>();
        foreach (var name in registry.SubKeyNames(view, root + @"\SERVICE_PROVIDERS"))
        {
            var v = registry.Values(view, root + @"\SERVICE_PROVIDERS\" + name);
            var dll = First(v, DllNames);
            string? full = null;
            var found = false;
            if (!string.IsNullOrWhiteSpace(dll))
            {
                full = files.Resolve(dll, dirs);
                found = full is not null;
            }

            providers.Add(new ServiceProviderInfo(name, dll, First(v, VendorNames), First(v, VersionNames), full, found));
        }

        var services = new List<LogicalServiceInfo>();
        foreach (var name in registry.SubKeyNames(view, root + @"\LOGICAL_SERVICES"))
        {
            var v = registry.Values(view, root + @"\LOGICAL_SERVICES\" + name);
            var classText = First(v, ClassNames) ?? string.Empty;
            var providerName = First(v, ProviderNames) ?? string.Empty;
            var provider = providers.FirstOrDefault(p => string.Equals(p.Name, providerName, StringComparison.OrdinalIgnoreCase));
            var cls = DeviceClasses.Parse(classText);
            if (cls == DeviceClassId.Unknown)
            {
                cls = DeviceClasses.Parse(name);
            }

            services.Add(new LogicalServiceInfo(name, cls, classText, providerName, provider?.DllName, provider?.Version, First(v, DeviceNames)));
        }

        return new XfsRegistryView(label, viewName, true, services, providers);
    }

    private static string? First(IReadOnlyDictionary<string, string> values, string[] names)
    {
        foreach (var n in names)
        {
            if (values.TryGetValue(n, out var v) && !string.IsNullOrWhiteSpace(v))
            {
                return v;
            }
        }

        return null;
    }
}
