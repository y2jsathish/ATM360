namespace Atm360.Agent.HostMonitor;

/// <summary>A minimum version for one component. Versions are compared as runs of digits (1.4.2 is below 1.10.0), which suits most BIOS and firmware schemes but not all.</summary>
public sealed class VersionBaseline
{
    /// <summary>"Bios", "AmtFirmware", "XfsManager", or the Component name of an entry in the firmware list.</summary>
    public string Component { get; set; } = string.Empty;

    public string MinVersion { get; set; } = string.Empty;
}

/// <summary>Configuration section "HostMonitor". Off by default. Nothing here lets the agent change the machine: it only reads.</summary>
public sealed class HostMonitorOptions
{
    public const string SectionName = "HostMonitor";

    public bool Enabled { get; set; }

    /// <summary>How often the fast measurements (CPU, memory, disks, network, services, applications) are taken and conditions judged.</summary>
    public TimeSpan SampleInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How often slow-changing facts (BIOS, firmware, XFS manager version, Intel AMT, operating system) are read again.</summary>
    public TimeSpan InventoryInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How often a snapshot is offered to the server, and whenever a condition changes.</summary>
    public TimeSpan ReportInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Windows services that must be running, by service name (not display name). Empty means none are watched.</summary>
    public List<string> Services { get; set; } = [];

    /// <summary>Applications that must be running, by process name without ".exe" (the ATM application, the vendor's monitoring client). Empty means none are watched.</summary>
    public List<string> Applications { get; set; } = [];

    public double CpuHighPercent { get; set; } = 90;

    public TimeSpan CpuRaiseAfter { get; set; } = TimeSpan.FromMinutes(5);

    public double MemoryLowPercent { get; set; } = 10;

    public TimeSpan MemoryRaiseAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>A fixed disk is "low" when free space is under this percentage or under <see cref="DiskLowFreeMb"/>.</summary>
    public double DiskLowPercent { get; set; } = 10;

    public long DiskLowFreeMb { get; set; } = 2048;

    public double DiskCriticalPercent { get; set; } = 5;

    public long DiskCriticalFreeMb { get; set; } = 512;

    public TimeSpan DiskRaiseAfter { get; set; } = TimeSpan.FromMinutes(2);

    public TimeSpan ServiceRaiseAfter { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan NetworkRaiseAfter { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>A pending restart only matters once it has been waiting this long.</summary>
    public TimeSpan PendingRebootAfter { get; set; } = TimeSpan.FromHours(24);

    public TimeSpan RemoteManagementRaiseAfter { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>A raised condition is cleared after it has been good for this long, so a value hovering at a threshold does not flap.</summary>
    public TimeSpan ClearAfter { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Raise RemoteManagementDown when Intel AMT is absent, not provisioned or its management service is stopped. Leave off at sites that do not use it.</summary>
    public bool RequireRemoteManagement { get; set; }

    public List<VersionBaseline> Baselines { get; set; } = [];

    /// <summary>Where the XFS manager library is. Empty means %SystemRoot%\System32\msxfs.dll.</summary>
    public string XfsManagerPath { get; set; } = string.Empty;

    /// <summary>
    /// Intel's MEInfo command-line tool, if the bank installs it (it reports the management engine's firmware version and Intel AMT state). Empty
    /// means it is not used and the firmware version is reported as unavailable. The tool is only ever run to read, with a time limit.
    /// </summary>
    public string MeInfoToolPath { get; set; } = string.Empty;

    public TimeSpan MeInfoTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The Intel Local Management Service, whose state tells whether the management channel is running.</summary>
    public string AmtServiceName { get; set; } = "LMS";

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (SampleInterval < TimeSpan.FromSeconds(5) || SampleInterval > TimeSpan.FromHours(1))
        {
            e.Add("SampleInterval must be 5 seconds to 1 hour.");
        }

        if (InventoryInterval < SampleInterval || ReportInterval < SampleInterval)
        {
            e.Add("InventoryInterval and ReportInterval must not be shorter than SampleInterval.");
        }

        if (CpuHighPercent is <= 0 or > 100 || MemoryLowPercent is <= 0 or >= 100 || DiskLowPercent is <= 0 or >= 100 || DiskCriticalPercent is <= 0 or >= 100)
        {
            e.Add("Percent thresholds must be between 0 and 100.");
        }

        if (DiskCriticalPercent >= DiskLowPercent || DiskCriticalFreeMb >= DiskLowFreeMb)
        {
            e.Add("The critical disk thresholds must be lower than the low ones.");
        }

        if (new[] { CpuRaiseAfter, MemoryRaiseAfter, DiskRaiseAfter, ServiceRaiseAfter, NetworkRaiseAfter, PendingRebootAfter, RemoteManagementRaiseAfter, ClearAfter }.Any(t => t < TimeSpan.Zero))
        {
            e.Add("Durations cannot be negative.");
        }

        if (Services.Any(string.IsNullOrWhiteSpace) || Applications.Any(string.IsNullOrWhiteSpace) || Services.Count > 100 || Applications.Count > 50)
        {
            e.Add("Services and Applications must be non-empty names (at most 100 and 50).");
        }

        if (Applications.Any(a => a.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
        {
            e.Add("Applications are process names without .exe.");
        }

        if (Baselines.Any(b => string.IsNullOrWhiteSpace(b.Component) || !Versions.HasNumber(b.MinVersion)))
        {
            e.Add("Every baseline needs a Component and a MinVersion that contains a number.");
        }

        if (MeInfoTimeout < TimeSpan.FromSeconds(1) || MeInfoTimeout > TimeSpan.FromMinutes(5))
        {
            e.Add("MeInfoTimeout must be 1 second to 5 minutes.");
        }

        return e;
    }
}
