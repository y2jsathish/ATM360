namespace Atm360.XfsExplorer.Core;

public enum ConnectionState
{
    Unknown,
    Disconnected,
    Connected,
    Busy,
    Error,
}

public enum HealthColor
{
    Gray,
    Green,
    Amber,
    Red,
}

public enum Severity
{
    Info,
    Warning,
    Error,
}

public static class StateColors
{
    public static HealthColor For(ConnectionState state) => state switch
    {
        ConnectionState.Connected => HealthColor.Green,
        ConnectionState.Busy => HealthColor.Amber,
        ConnectionState.Error => HealthColor.Red,
        ConnectionState.Disconnected => HealthColor.Gray,
        _ => HealthColor.Gray,
    };
}

/// <summary>The XFS device classes the Explorer can open (class number per CEN/XFS).</summary>
public enum DeviceClassId
{
    Unknown = 0,
    Ptr = 1,
    Idc = 2,
    Cdm = 3,
    Pin = 4,
    Chk = 5,
    Dep = 6,
    Siu = 8,
    Cam = 10,
    Cim = 13,
    Bcr = 15,
}

public static class DeviceClasses
{
    /// <summary>Classes the Explorer opens by default, in tab order. CRM is a vendor name for a recycler and is reached through CIM/CDM.</summary>
    public static IReadOnlyList<DeviceClassId> Supported { get; } =
        [DeviceClassId.Cdm, DeviceClassId.Idc, DeviceClassId.Ptr, DeviceClassId.Pin, DeviceClassId.Siu, DeviceClassId.Cim, DeviceClassId.Dep, DeviceClassId.Cam, DeviceClassId.Bcr];

    public static string ShortName(DeviceClassId id) => id switch
    {
        DeviceClassId.Ptr => "PTR",
        DeviceClassId.Idc => "IDC",
        DeviceClassId.Cdm => "CDM",
        DeviceClassId.Pin => "PIN",
        DeviceClassId.Chk => "CHK",
        DeviceClassId.Dep => "DEP",
        DeviceClassId.Siu => "SIU",
        DeviceClassId.Cam => "CAM",
        DeviceClassId.Cim => "CIM",
        DeviceClassId.Bcr => "BCR",
        _ => "UNK",
    };

    /// <summary>Class from the registry's class string (for example "CDM", "IDC" or "CDM30"). Unknown strings give Unknown.</summary>
    public static DeviceClassId Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return DeviceClassId.Unknown;
        }

        var t = text.Trim().ToUpperInvariant();
        foreach (var id in Enum.GetValues<DeviceClassId>())
        {
            if (id != DeviceClassId.Unknown && t.StartsWith(ShortName(id), StringComparison.Ordinal))
            {
                return id;
            }
        }

        return DeviceClassId.Unknown;
    }

    /// <summary>The WFSGetInfo status category of a class: class * 100 + 1 (WFS_INF_xxx_STATUS).</summary>
    public static uint StatusCategory(DeviceClassId id) => ((uint)id * 100) + 1;

    /// <summary>The WFSGetInfo capabilities category of a class: class * 100 + 2.</summary>
    public static uint CapabilitiesCategory(DeviceClassId id) => ((uint)id * 100) + 2;
}

/// <summary>One configured logical service, from the XFS registry.</summary>
public sealed record LogicalServiceInfo(
    string LogicalName,
    DeviceClassId DeviceClass,
    string ClassText,
    string ProviderName,
    string? ProviderDll,
    string? ProviderVersion,
    string? DeviceName);

public sealed record ServiceProviderInfo(string Name, string? DllName, string? Vendor, string? Version, string? FullPath, bool DllFound);

public sealed record XfsRegistryView(string Hive, string View, bool KeyPresent, IReadOnlyList<LogicalServiceInfo> LogicalServices, IReadOnlyList<ServiceProviderInfo> Providers);

public sealed record LoadedModule(string Name, string Path, string? Version, string? Company);

public sealed record EnvironmentSnapshot(
    DateTimeOffset CapturedAt,
    string MachineName,
    string OsDescription,
    string OsVersion,
    bool Is64BitOs,
    bool Is64BitProcess,
    string? XfsManagerDllPath,
    string? XfsManagerDllVersion,
    bool XfsManagerLoadable,
    string? XfsManagerVersion,
    string? DetectedVendor,
    string? DetectedModel,
    IReadOnlyList<XfsRegistryView> Registry,
    IReadOnlyList<LoadedModule> XfsModules,
    IReadOnlyList<string> Warnings);

/// <summary>A raw XFS capture: the WFSRESULT header plus the first bytes of the payload buffer.</summary>
public sealed record RawXfsResult(
    uint RequestId,
    ushort ServiceHandle,
    int ResultCode,
    uint CommandOrEventId,
    DateTime? ResultTimestampLocal,
    ulong BufferAddress,
    int BufferBytesCaptured,
    bool BufferTruncated,
    string BufferHex,
    string? BufferNote);

/// <summary>One WFSGetInfo status read: raw bytes, parsed object, JSON and any error.</summary>
public sealed record StatusCapture(
    DateTimeOffset CapturedAt,
    string LogicalName,
    DeviceClassId DeviceClass,
    uint Category,
    long ElapsedMs,
    bool Success,
    int? ResultCode,
    string? ErrorText,
    RawXfsResult? Raw,
    string? ParsedJson,
    IReadOnlyDictionary<string, string> Fields,
    HealthColor Health);

public sealed record ConnectionInfo(
    string LogicalName,
    DeviceClassId DeviceClass,
    ConnectionState State,
    ushort? ServiceHandle,
    string? ServiceVersion,
    string? SpiVersion,
    int? LastResultCode,
    string? LastError,
    DateTimeOffset ChangedAt,
    long OpenElapsedMs);
