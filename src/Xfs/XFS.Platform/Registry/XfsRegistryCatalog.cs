using Atm360.Xfs.Platform.Discovery;

namespace Atm360.Xfs.Platform.Registry;

/// <summary>One logical service from the XFS registry. <see cref="ClassText"/> is the raw class string (for example "CDM" or "CDM30").</summary>
public sealed record XfsLogicalServiceEntry(string LogicalName, string ClassText, string ProviderName, string? ProviderDll, string? ProviderVersion, string? DeviceName);

public sealed record XfsServiceProviderEntry(string Name, string? DllName, string? Vendor, string? Version, string? FullPath, bool DllFound);

public sealed record XfsRegistryHiveView(string Hive, string View, bool KeyPresent, IReadOnlyList<XfsLogicalServiceEntry> LogicalServices, IReadOnlyList<XfsServiceProviderEntry> Providers);

/// <summary>
/// The one reader of the CEN/XFS configuration tree (<c>HKLM\SOFTWARE\XFS</c>, the 32-bit view, <c>HKU\.DEFAULT\XFS</c>, <c>HKCU\XFS</c>):
/// LOGICAL_SERVICES and SERVICE_PROVIDERS. Standard key names are used; value-name spellings vary between vendors, so several candidates are
/// accepted. Read-only. Used by the Agent (logical-name validation) and the Explorer (certification evidence).
/// </summary>
public sealed class XfsRegistryCatalog(IXfsRegistryReader registry, IXfsFileProbe files, IReadOnlyList<string>? searchRoots = null)
{
    public const string XfsRoot = @"SOFTWARE\XFS";
    public const string UserRoot = "XFS";

    private static readonly string[] ClassNames = ["class", "Class", "device_class"];
    private static readonly string[] ProviderNames = ["provider", "Provider", "service_provider"];
    private static readonly string[] DllNames = ["dllname", "DllName", "dll", "path"];
    private static readonly string[] VendorNames = ["vendor_name", "VendorName", "vendor"];
    private static readonly string[] VersionNames = ["version", "Version", "spi_version", "SPIVersion"];
    private static readonly string[] DeviceNames = ["device", "Device", "devicename", "DeviceName", "name"];

    public IReadOnlyList<XfsRegistryHiveView> Scan(IEnumerable<string>? dllSearchDirectories = null)
    {
        var dirs = dllSearchDirectories?.ToList() ?? [];
        var views = searchRoots is null
            ? new[]
            {
                ScanOne(XfsRegistryViewKind.Native64, @"HKLM\SOFTWARE\XFS", XfsRoot, dirs),
                ScanOne(XfsRegistryViewKind.Wow6432, @"HKLM\SOFTWARE\WOW6432Node\XFS (32-bit view)", XfsRoot, dirs),
                ScanOne(XfsRegistryViewKind.UsersDefault, @"HKU\.DEFAULT\XFS", UserRoot, dirs),
                ScanOne(XfsRegistryViewKind.CurrentUser, @"HKCU\XFS", UserRoot, dirs),
            }
            : searchRoots.Select(r => ScanConfigured(r, dirs)).OfType<XfsRegistryHiveView>().ToArray();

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

    /// <summary>One configured root (<c>Xfs:RegistrySearchRoots</c>). Null when the entry cannot be read (bad syntax or a user hive other than .DEFAULT).</summary>
    private XfsRegistryHiveView? ScanConfigured(string text, List<string> dirs)
    {
        if (!Configuration.XfsRegistryRoot.TryParse(text, out var root))
        {
            return null;
        }

        const string Wow = @"SOFTWARE\WOW6432Node\";
        return root.Hive switch
        {
            "HKLM" when root.SubKey.StartsWith(Wow, StringComparison.OrdinalIgnoreCase) =>
                ScanOne(XfsRegistryViewKind.Wow6432, text + " (32-bit view)", "SOFTWARE\\" + root.SubKey[Wow.Length..], dirs),
            "HKLM" => ScanOne(XfsRegistryViewKind.Native64, text, root.SubKey, dirs),
            "HKU" when root.SubKey.StartsWith(@".DEFAULT\", StringComparison.OrdinalIgnoreCase) =>
                ScanOne(XfsRegistryViewKind.UsersDefault, text, root.SubKey[@".DEFAULT\".Length..], dirs),
            "HKCU" => ScanOne(XfsRegistryViewKind.CurrentUser, text, root.SubKey, dirs),
            _ => null,
        };
    }

    /// <summary>The logical service names found in any view, distinct, in registry order.</summary>
    public IReadOnlyList<string> LogicalServiceNames() =>
        [.. Scan().SelectMany(v => v.LogicalServices).Select(s => s.LogicalName).Distinct(StringComparer.OrdinalIgnoreCase)];

    private XfsRegistryHiveView ScanOne(XfsRegistryViewKind view, string label, string root, List<string> dirs)
    {
        var viewName = view switch
        {
            XfsRegistryViewKind.Native64 => "64-bit",
            XfsRegistryViewKind.Wow6432 => "32-bit",
            XfsRegistryViewKind.UsersDefault => "HKU .DEFAULT",
            _ => "HKCU",
        };
        if (!registry.KeyExists(view, root))
        {
            return new XfsRegistryHiveView(label, viewName, false, [], []);
        }

        var providers = new List<XfsServiceProviderEntry>();
        foreach (var name in registry.SubKeyNames(view, root + @"\SERVICE_PROVIDERS"))
        {
            var v = registry.Values(view, root + @"\SERVICE_PROVIDERS\" + name);
            var dll = First(v, DllNames);
            string? full = null;
            if (!string.IsNullOrWhiteSpace(dll))
            {
                full = files.Resolve(dll, dirs);
            }

            providers.Add(new XfsServiceProviderEntry(name, dll, First(v, VendorNames), First(v, VersionNames), full, full is not null));
        }

        var services = new List<XfsLogicalServiceEntry>();
        foreach (var name in registry.SubKeyNames(view, root + @"\LOGICAL_SERVICES"))
        {
            var v = registry.Values(view, root + @"\LOGICAL_SERVICES\" + name);
            var providerName = First(v, ProviderNames) ?? string.Empty;
            var provider = providers.FirstOrDefault(p => string.Equals(p.Name, providerName, StringComparison.OrdinalIgnoreCase));
            services.Add(new XfsLogicalServiceEntry(name, First(v, ClassNames) ?? string.Empty, providerName, provider?.DllName, provider?.Version, First(v, DeviceNames)));
        }

        return new XfsRegistryHiveView(label, viewName, true, services, providers);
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
