namespace Atm360.RemoteOperations;

/// <summary>Everything is off by default. Turning the platform on does not turn on any command type; each type is listed by name.</summary>
public sealed class RemoteOperationsOptions
{
    public const string SectionName = "RemoteOperations";

    public bool Enabled { get; set; }

    /// <summary>The command types this site allows. A type must also be in the catalogue. Empty means no command can be submitted.</summary>
    public HashSet<string> EnabledCommandTypes { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Approvals needed per level. Level 2 needs at least 1 and Level 3 at least 2; a lower value is refused at startup.</summary>
    public int Level2Approvals { get; set; } = 1;

    public int Level3Approvals { get; set; } = 2;

    /// <summary>An approval older than this no longer counts, so a stale approval cannot be used days later.</summary>
    public TimeSpan ApprovalValidity { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>How long an unapproved or undelivered command waits before it times out.</summary>
    public TimeSpan QueueTimeToLive { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The signed command lives this long once the agent can fetch it. The agent refuses it afterwards.</summary>
    public TimeSpan EnvelopeValidity { get; set; } = TimeSpan.FromMinutes(10);

    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(60);

    public int MaxDeliveryAttempts { get; set; } = 5;

    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(15);

    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Open commands one ATM may have at once. Stops a runaway script or a duplicate flood.</summary>
    public int MaxOpenCommandsPerAtm { get; set; } = 5;

    /// <summary>Off by default. When on, an Administrator may release a Level 2 or 3 command without the normal approvals, with a written reason that is audited and alerted. It never lifts the allow-list or the prohibited-capability guard.</summary>
    public bool EmergencyOverrideEnabled { get; set; }

    public int EmergencyReasonMinimumLength { get; set; } = 20;

    /// <summary>Refuse commands for ATMs that are inside a change freeze.</summary>
    public bool RespectChangeFreeze { get; set; } = true;

    /// <summary>Where received evidence bundles are kept (a folder on the server with access limited to the service account). Required when Enabled.</summary>
    public string EvidenceDirectory { get; set; } = string.Empty;

    public int MaxBundleMegabytes { get; set; } = 100;

    /// <summary>A bundle without a valid signature from the sending ATM's certificate is refused. Leave on.</summary>
    public bool RequireSignedBundles { get; set; } = true;

    public int EvidenceRetentionDays { get; set; } = 90;

    public int MaxBundlesPerAtm { get; set; } = 50;

    public int MaxEvidenceTotalGigabytes { get; set; } = 50;

    /// <summary>Thumbprint (LocalMachine\My) of the ECDSA P-256 certificate whose private key signs commands. Required when Enabled outside Development.</summary>
    public string SigningCertificateThumbprint { get; set; } = string.Empty;

    /// <summary>File holding the audit HMAC key (at least 32 bytes, raw or base64), readable only by the service account. Required when Enabled outside Development.</summary>
    public string AuditKeyFile { get; set; } = string.Empty;

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (Level2Approvals < 1)
        {
            e.Add("Level2Approvals must be at least 1.");
        }

        if (Level3Approvals < 2)
        {
            e.Add("Level3Approvals must be at least 2 (two-person approval).");
        }

        if (ApprovalValidity <= TimeSpan.Zero || QueueTimeToLive <= TimeSpan.Zero || EnvelopeValidity <= TimeSpan.Zero || LeaseDuration <= TimeSpan.Zero)
        {
            e.Add("ApprovalValidity, QueueTimeToLive, EnvelopeValidity and LeaseDuration must be positive.");
        }

        if (MaxDeliveryAttempts is < 1 or > 20)
        {
            e.Add("MaxDeliveryAttempts must be between 1 and 20.");
        }

        if (RetryBaseDelay <= TimeSpan.Zero || RetryMaxDelay < RetryBaseDelay)
        {
            e.Add("RetryBaseDelay must be positive and not above RetryMaxDelay.");
        }

        if (MaxOpenCommandsPerAtm < 1)
        {
            e.Add("MaxOpenCommandsPerAtm must be at least 1.");
        }

        if (EmergencyReasonMinimumLength < 10)
        {
            e.Add("EmergencyReasonMinimumLength must be at least 10.");
        }

        if (MaxBundleMegabytes is < 1 or > 2000 || EvidenceRetentionDays < 1 || MaxBundlesPerAtm < 1 || MaxEvidenceTotalGigabytes < 1)
        {
            e.Add("MaxBundleMegabytes (1 to 2000), EvidenceRetentionDays, MaxBundlesPerAtm and MaxEvidenceTotalGigabytes must be positive.");
        }

        return e;
    }

    public int ApprovalsFor(RiskLevel level) => level switch
    {
        RiskLevel.Level1 => 0,
        RiskLevel.Level2 => Math.Max(1, Level2Approvals),
        _ => Math.Max(2, Level3Approvals),
    };
}
