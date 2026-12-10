namespace Atm360.Health;

/// <summary>
/// Every number the score depends on. The defaults are a starting point for a bank to tune, not a standard. <see cref="AlgorithmVersion"/> is written with
/// each score so a change of numbers can be told apart in the history.
/// </summary>
public sealed class HealthOptions
{
    public string AlgorithmVersion { get; set; } = "1.0";

    /// <summary>Relative weight of each category. A category that is left out for an ATM does not count, and the others are re-weighted.</summary>
    public Dictionary<HealthCategory, int> Weights { get; set; } = new()
    {
        [HealthCategory.Device] = 30,
        [HealthCategory.Cash] = 20,
        [HealthCategory.Network] = 20,
        [HealthCategory.Security] = 15,
        [HealthCategory.Service] = 10,
        [HealthCategory.Os] = 5,
    };

    /// <summary>Points taken off a category for each distinct alert type, by the alert's severity (1 Info to 5 Critical).</summary>
    public Dictionary<byte, int> Penalty { get; set; } = new() { [1] = 0, [2] = 5, [3] = 10, [4] = 25, [5] = 40 };

    /// <summary>Which category an alert type belongs to. A type that is not listed counts against the device.</summary>
    public Dictionary<string, HealthCategory> CategoryByAlertType { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AtmOffline"] = HealthCategory.Network,
        ["DeviceUnreachable"] = HealthCategory.Device,
        ["CashEmpty"] = HealthCategory.Cash,
        ["CashLow"] = HealthCategory.Cash,
        ["PaperOut"] = HealthCategory.Device,
        ["PaperLow"] = HealthCategory.Device,
        ["HardwareError"] = HealthCategory.Device,
        ["MechanicalError"] = HealthCategory.Device,
        ["DeviceOutOfService"] = HealthCategory.Device,
        ["Tamper"] = HealthCategory.Security,
        ["SafeOpen"] = HealthCategory.Security,
        ["DoorOpen"] = HealthCategory.Security,
        ["FraudSuspected"] = HealthCategory.Security,

        // Phase 13: conditions the agent raises about the computer itself.
        ["CpuHigh"] = HealthCategory.Service,
        ["MemoryLow"] = HealthCategory.Service,
        ["DiskLow"] = HealthCategory.Service,
        ["DiskCritical"] = HealthCategory.Service,
        ["ServiceStopped"] = HealthCategory.Service,
        ["ApplicationDown"] = HealthCategory.Service,
        ["XfsManagerMissing"] = HealthCategory.Service,
        ["RemoteManagementDown"] = HealthCategory.Service,
        ["NetworkDown"] = HealthCategory.Network,
        ["PendingReboot"] = HealthCategory.Os,
        ["FirmwareBelowBaseline"] = HealthCategory.Os,
    };

    /// <summary>Lowest overall score of the Healthy band.</summary>
    public int HealthyFrom { get; set; } = 80;

    /// <summary>Lowest overall score of the Degraded band; below it is Critical.</summary>
    public int DegradedFrom { get; set; } = 50;

    /// <summary>To move to a better band the score must clear that band's lower edge by this many points. Getting worse is immediate.</summary>
    public int RecoveryMargin { get; set; } = 5;

    /// <summary>A heartbeat older than this is late (network score 60).</summary>
    public TimeSpan HeartbeatLateAfter { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>A heartbeat older than this means the ATM is silent: network 0, nothing else is trusted, overall capped at <see cref="SilentCeiling"/>.</summary>
    public TimeSpan SilentAfter { get; set; } = TimeSpan.FromSeconds(120);

    public int LateNetworkScore { get; set; } = 60;

    public int SilentCeiling { get; set; } = 40;

    /// <summary>The overall score can never be above this while an alert of that severity (4 Major, 5 Critical) is active, however good the rest is.</summary>
    public Dictionary<byte, int> AlertCeiling { get; set; } = new() { [4] = 79, [5] = 49 };

    /// <summary>Clock offset of the agent against the server, in milliseconds: at or above the key takes the value off the network score. Wrong clocks break certificates and event ordering.</summary>
    public Dictionary<int, int> ClockOffsetPenalty { get; set; } = new() { [60_000] = 10, [300_000] = 30 };

    /// <summary>Events waiting in the agent's outbox: at or above the key takes the value off the service score. A backlog means the link or the server is not keeping up.</summary>
    public Dictionary<int, int> BacklogPenalty { get; set; } = new() { [20] = 5, [200] = 20, [1000] = 40 };

    /// <summary>An agent that started less than this long ago has just restarted.</summary>
    public TimeSpan RecentRestart { get; set; } = TimeSpan.FromMinutes(5);

    public int RecentRestartPenalty { get; set; } = 5;

    /// <summary>Operating systems the vendor no longer patches, matched by the start of core.ATM.OperatingSystem. Edit to match the bank's policy.</summary>
    public List<string> UnsupportedOperatingSystems { get; set; } = ["Windows XP", "Windows Vista", "Windows 7", "Windows 8", "Windows Server 2003", "Windows Server 2008", "Windows Embedded POSReady 2009", "Windows Embedded Standard 7"];

    public int UnsupportedOsScore { get; set; } = 40;

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (string.IsNullOrWhiteSpace(AlgorithmVersion) || AlgorithmVersion.Length > 16)
        {
            e.Add("AlgorithmVersion must be 1 to 16 characters.");
        }

        if (Weights.Values.Any(w => w < 0) || Weights.Values.Sum() <= 0)
        {
            e.Add("Weights must not be negative and must add up to more than zero.");
        }

        if (HealthyFrom is < 1 or > 100 || DegradedFrom is < 1 || DegradedFrom >= HealthyFrom)
        {
            e.Add("Bands must satisfy 1 <= DegradedFrom < HealthyFrom <= 100.");
        }

        if (RecoveryMargin is < 0 or > 20)
        {
            e.Add("RecoveryMargin must be 0 to 20.");
        }

        if (HeartbeatLateAfter <= TimeSpan.Zero || SilentAfter <= HeartbeatLateAfter)
        {
            e.Add("SilentAfter must be longer than HeartbeatLateAfter, which must be positive.");
        }

        if (Penalty.Values.Any(p => p is < 0 or > 100) || AlertCeiling.Values.Any(c => c is < 0 or > 100) || LateNetworkScore is < 0 or > 100 || SilentCeiling is < 0 or > 100 || UnsupportedOsScore is < 0 or > 100)
        {
            e.Add("Penalties, ceilings and scores must be between 0 and 100.");
        }

        return e;
    }
}
