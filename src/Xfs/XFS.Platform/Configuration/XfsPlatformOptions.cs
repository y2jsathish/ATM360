namespace Atm360.Xfs.Platform.Configuration;

/// <summary>How the XFS environment is found.</summary>
public enum XfsDiscoveryMode
{
    /// <summary>Search the configured locations in the documented order.</summary>
    Auto = 0,

    /// <summary>Use only <see cref="XfsPlatformOptions.DllPath"/>; nothing is searched.</summary>
    Configured = 1,
}

/// <summary>
/// ENVIRONMENT settings only (Rule 1): where things are on this machine. Vendor behaviour (status and event mappings, version
/// compatibility, capability rules) is code in the profiles and must never be added here. Bound from configuration section
/// <see cref="SectionName"/>.
/// </summary>
public sealed class XfsPlatformOptions
{
    public const string SectionName = "Xfs";

    public XfsDiscoveryMode DiscoveryMode { get; set; } = XfsDiscoveryMode.Auto;

    /// <summary>Explicit XFS manager DLL. Searched first, then the ATM360_XFS_DLL environment variable.</summary>
    public string? DllPath { get; set; }

    /// <summary>Extra DLL locations searched after the system folders, in order. The default holds the Diebold Nixdorf ProBase location seen on the DN200V.</summary>
    public List<string> AdditionalDllPaths { get; set; } = [@"C:\ProBase\bin\msxfs.dll"];

    /// <summary>Registry roots holding the XFS configuration (SERVICE_PROVIDERS, LOGICAL_SERVICES). HKU\.DEFAULT is where the DN200V keeps its logical services.</summary>
    public List<string> RegistrySearchRoots { get; set; } =
    [
        @"HKLM\SOFTWARE\XFS",
        @"HKLM\SOFTWARE\WOW6432Node\XFS",
        @"HKU\.DEFAULT\XFS",
    ];

    /// <summary>Extra vendor install folders, keyed by vendor id (for example "DN"); searched for msxfs.dll and used as vendor evidence.</summary>
    public Dictionary<string, List<string>> CustomVendorPaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Forces a profile by id and skips detection. Empty means detect.</summary>
    public string? VendorOverride { get; set; }

    /// <summary>Folder where certification evidence is written.</summary>
    public string EvidencePath { get; set; } = "vendor-lab";

    /// <summary>Folder where XFS traces are stored.</summary>
    public string TraceStoragePath { get; set; } = "traces";

    /// <summary>How long a discovery result is reused.</summary>
    public int DiscoveryCacheSeconds { get; set; } = 300;
}
