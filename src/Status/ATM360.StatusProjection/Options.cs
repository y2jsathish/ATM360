namespace Atm360.StatusProjection;

/// <summary>How device failures roll up into the ATM's operational state.</summary>
public enum CriticalDevicePolicy
{
    /// <summary>Any critical device failed means OutOfService (the Phase 2 rule).</summary>
    AnyFailureIsOutOfService = 0,

    /// <summary>One critical device failed means Degraded; <see cref="StatusProjectionOptions.OutOfServiceAtCriticalFailures"/> or more means OutOfService.</summary>
    Tiered = 1,
}

/// <summary>Configuration section "StatusProjection". Off by default.</summary>
public sealed class StatusProjectionOptions
{
    public const string SectionName = "StatusProjection";

    public bool Enabled { get; set; }

    /// <summary>How often the whole fleet is projected.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>ATMs read and written per round trip.</summary>
    public int PageSize { get; set; } = 1000;

    /// <summary>No heartbeat for this long: Silent.</summary>
    public TimeSpan SilentAfter { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>No heartbeat for this long: Disconnected (the ATM is offline).</summary>
    public TimeSpan DisconnectedAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>A device status older than this is flagged stale in the reason. It still counts, because a silent ATM keeps its last known state.</summary>
    public TimeSpan DeviceStaleAfter { get; set; } = TimeSpan.FromMinutes(30);

    public CriticalDevicePolicy Policy { get; set; } = CriticalDevicePolicy.Tiered;

    public int OutOfServiceAtCriticalFailures { get; set; } = 2;

    /// <summary>Device classes whose failure affects service: card reader 1, dispenser 2, recycler 3. A receipt printer, PIN pad or SIU failure only degrades.</summary>
    public IReadOnlyList<byte> CriticalDeviceClasses { get; set; } = [1, 2, 3];

    /// <summary>An active alert at this severity or above (4 Major, 5 Critical) makes an otherwise healthy ATM Degraded.</summary>
    public byte DegradedAlertSeverity { get; set; } = 4;

    /// <summary>A transition is pushed to dashboards after it is written. Failures are logged and never stop a cycle.</summary>
    public bool Publish { get; set; } = true;

    public TimeSpan HistoryRetention { get; set; } = TimeSpan.FromDays(90);

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (Interval < TimeSpan.FromSeconds(1) || Interval > TimeSpan.FromMinutes(10))
        {
            e.Add("Interval must be between 1 second and 10 minutes.");
        }

        if (PageSize is < 10 or > 10_000)
        {
            e.Add("PageSize must be 10 to 10000.");
        }

        if (SilentAfter < TimeSpan.FromSeconds(10) || DisconnectedAfter <= SilentAfter)
        {
            e.Add("SilentAfter must be at least 10 seconds and DisconnectedAfter must be longer than it.");
        }

        if (DeviceStaleAfter < TimeSpan.FromMinutes(1))
        {
            e.Add("DeviceStaleAfter must be at least 1 minute.");
        }

        if (OutOfServiceAtCriticalFailures is < 1 or > 10)
        {
            e.Add("OutOfServiceAtCriticalFailures must be 1 to 10.");
        }

        if (CriticalDeviceClasses.Count == 0 || CriticalDeviceClasses.Any(c => c is < 1 or > 7))
        {
            e.Add("CriticalDeviceClasses must list device classes 1 to 7.");
        }

        if (DegradedAlertSeverity is < 1 or > 5)
        {
            e.Add("DegradedAlertSeverity must be 1 to 5.");
        }

        if (HistoryRetention < TimeSpan.FromDays(1))
        {
            e.Add("HistoryRetention must be at least one day.");
        }

        return e;
    }
}
