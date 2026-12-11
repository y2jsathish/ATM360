using Atm360.AssetManagement;

namespace Atm360.CertificateManagement;

/// <summary>Options under <c>FleetManagement:Certificates</c>. Off by default.</summary>
public sealed class CertificateOptions
{
    public bool Enabled { get; set; }

    /// <summary>A certificate this close to expiry needs a renewal.</summary>
    public int RenewalWarningDays { get; set; } = 60;

    public int MinRsaBits { get; set; } = 2048;

    public int MinEcBits { get; set; } = 256;

    /// <summary>For agent client certificates: group 1 is the terminal id named in the subject. Same default as the API's agent certificate check.</summary>
    public string AgentSubjectPattern { get; set; } = "CN=([^,]+)";

    public IEnumerable<string> Validate()
    {
        if (RenewalWarningDays is < 1 or > 365)
        {
            yield return "FleetManagement:Certificates:RenewalWarningDays must be between 1 and 365.";
        }

        if (MinRsaBits < 2048)
        {
            yield return "FleetManagement:Certificates:MinRsaBits must be at least 2048.";
        }

        if (MinEcBits < 256)
        {
            yield return "FleetManagement:Certificates:MinEcBits must be at least 256.";
        }

        string? bad = null;
        try
        {
            _ = new System.Text.RegularExpressions.Regex(AgentSubjectPattern, System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        }
        catch (ArgumentException e)
        {
            bad = e.Message;
        }

        if (bad is not null)
        {
            yield return $"FleetManagement:Certificates:AgentSubjectPattern is not a valid pattern: {bad}";
        }
    }
}

/// <summary>Same values as the <c>Purpose</c> column of <c>fleet.Certificate</c>.</summary>
public enum CertificatePurpose : byte
{
    AgentClientAuth = 1,
    ServerTls = 2,
    CommandSigning = 3,
    Other = 4,
}

/// <summary>Same values as the <c>State</c> column. Expiry is not a stored state: it is worked out from the dates.</summary>
public enum CertificateState : byte
{
    Active = 1,
    Superseded = 2,
    Revoked = 3,
}

/// <summary>
/// The public facts about one certificate. There is no field for private keys, key files, passwords or the certificate body: only what an expiry or policy check needs.
/// A certificate for a terminal carries that terminal's bank, region and vendor so the usual scope applies.
/// </summary>
public sealed record CertificateRecord
{
    public required Guid Id { get; init; }

    public long Seq { get; init; }

    public required string BankCode { get; init; }

    public required string RegionCode { get; init; }

    public FleetVendor? Vendor { get; init; }

    public Guid? AssetId { get; init; }

    public string? TerminalId { get; init; }

    public required CertificatePurpose Purpose { get; init; }

    /// <summary>Upper-case hexadecimal, 40 (SHA-1) or 64 (SHA-256) characters.</summary>
    public required string Thumbprint { get; init; }

    public required string Subject { get; init; }

    public required string Issuer { get; init; }

    public required string SerialNumber { get; init; }

    public required DateTimeOffset NotBeforeUtc { get; init; }

    public required DateTimeOffset NotAfterUtc { get; init; }

    public required string KeyAlgorithm { get; init; }

    public required int KeySizeBits { get; init; }

    public CertificateState State { get; init; } = CertificateState.Active;

    public string? StateReason { get; init; }

    public required DateTimeOffset FirstSeenUtc { get; init; }

    public required DateTimeOffset LastSeenUtc { get; init; }

    public required string Source { get; init; }

    public long Revision { get; init; } = 1;
}

public enum RenewalState : byte
{
    Open = 1,
    InProgress = 2,
    Completed = 3,
    Cancelled = 4,
}

/// <summary>Tracks that someone is replacing a certificate. The platform does not issue or install anything: the CA issues, and installation is a separate approved operation.</summary>
public sealed record RenewalRequest
{
    public required Guid Id { get; init; }

    public required Guid CertificateId { get; init; }

    public string? TerminalId { get; init; }

    public required CertificatePurpose Purpose { get; init; }

    public RenewalState State { get; init; } = RenewalState.Open;

    public required string RequestedBy { get; init; }

    public string? Note { get; init; }

    public required DateTimeOffset CreatedUtc { get; init; }

    public DateTimeOffset? CompletedUtc { get; init; }

    /// <summary>Thumbprint of the certificate that replaced this one, set when the replacement was seen.</summary>
    public string? ReplacementThumbprint { get; init; }

    public long Revision { get; init; } = 1;

    public bool IsOpen => State is RenewalState.Open or RenewalState.InProgress;
}

public enum CertificateHealth
{
    Good,
    RenewSoon,
    Expired,
    NotYetValid,
    Revoked,
    Superseded,
    WeakKey,
    WrongSubject,
}

public sealed record CertificateObservation
{
    public required CertificatePurpose Purpose { get; init; }

    public string? TerminalId { get; init; }

    public string? BankCode { get; init; }

    public string? RegionCode { get; init; }

    public required string Thumbprint { get; init; }

    public required string Subject { get; init; }

    public required string Issuer { get; init; }

    public required string SerialNumber { get; init; }

    public required DateTimeOffset NotBeforeUtc { get; init; }

    public required DateTimeOffset NotAfterUtc { get; init; }

    public required string KeyAlgorithm { get; init; }

    public required int KeySizeBits { get; init; }

    public required string Source { get; init; }
}

public sealed record CertificateQuery
{
    public string? BankCode { get; init; }

    public string? RegionCode { get; init; }

    public string? TerminalId { get; init; }

    public CertificatePurpose? Purpose { get; init; }

    public CertificateState? State { get; init; }

    /// <summary>Only certificates that expire on or before this time.</summary>
    public DateTimeOffset? ExpiresBefore { get; init; }

    public long AfterSeq { get; init; }

    public int PageSize { get; init; } = 100;
}
