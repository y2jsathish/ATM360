namespace Atm360.Api.Contracts;

/// <summary>
/// What the agent reports about the computer it runs on (Phase 13). A section that is null could not be read on that machine; the reason is in
/// <see cref="HostSnapshotDto.Unavailable"/>. Null is never "fine": nothing reads a missing section as healthy.
/// </summary>
public sealed class HostSnapshotDto
{
    public DateTimeOffset CapturedUtc { get; set; }

    public CpuDto? Cpu { get; set; }

    public MemoryDto? Memory { get; set; }

    public List<DiskDto>? Disks { get; set; }

    public NetworkDto? Network { get; set; }

    public List<ServiceStateDto>? Services { get; set; }

    public List<ApplicationStateDto>? Applications { get; set; }

    public XfsManagerDto? XfsManager { get; set; }

    public BiosDto? Bios { get; set; }

    public AmtDto? Amt { get; set; }

    public OsDto? Os { get; set; }

    /// <summary>Component firmware and driver versions the agent knows: ME firmware, device firmware from the XFS inventory and so on.</summary>
    public List<FirmwareDto>? Firmware { get; set; }

    /// <summary>Conditions the agent currently holds raised (names as in the alert rules), so a person can see why without reading events.</summary>
    public List<string> ActiveConditions { get; set; } = [];

    public List<UnavailableDto> Unavailable { get; set; } = [];
}

public sealed record CpuDto(double Percent, int LogicalCores);

public sealed record MemoryDto(long TotalMb, long AvailableMb);

public sealed record DiskDto(string Name, string Kind, long TotalMb, long FreeMb);

public sealed record NetworkAdapterDto(string Name, bool Up, long? SpeedMbps);

public sealed record NetworkDto(List<NetworkAdapterDto> Adapters);

public sealed record ServiceStateDto(string Name, string State, string? StartType);

public sealed record ApplicationStateDto(string Name, bool Running, int? ProcessCount);

public sealed record XfsManagerDto(bool Installed, string? Version, string? Path);

public sealed record BiosDto(string? Vendor, string? Version, string? ReleaseDate, string? SystemManufacturer, string? SystemProduct);

/// <summary>Intel Active Management Technology, read-only. Provisioning is "Provisioned", "NotProvisioned" or "Unknown".</summary>
public sealed record AmtDto(bool? Present, string? FirmwareVersion, string? Provisioning, bool? ManagementServiceRunning);

public sealed record OsDto(string Name, string? Version, string? Build, DateTimeOffset? LastBootUtc, bool? PendingReboot);

public sealed record FirmwareDto(string Component, string Version);

public sealed record UnavailableDto(string Section, string Reason);

public sealed class HostSnapshotRequest
{
    public string TerminalId { get; set; } = string.Empty;

    public HostSnapshotDto Snapshot { get; set; } = new();
}

public sealed record HostSnapshotResult(bool Stored, DateTimeOffset ServerUtc);

/// <summary>The latest snapshot of one ATM's computer as the server holds it.</summary>
public sealed record HostDto(
    string TerminalId,
    DateTimeOffset CapturedUtc,
    DateTimeOffset ReceivedUtc,
    HostSnapshotDto Snapshot);

/// <summary>How many ATMs report each version of one component, so a rollout or a lagging firmware shows at a glance.</summary>
public sealed record VersionCountDto(string? Vendor, string? Version, int AtmCount, IReadOnlyList<string> SampleTerminals);

public sealed record VersionInventoryDto(string Kind, int AtmsReporting, int AtmsNotReporting, IReadOnlyList<VersionCountDto> Versions);
