namespace Atm360.Api;

/// <summary>Which surfaces this instance exposes. The agent-facing and the user-facing sites are the same binary with different switches (Phase 1: two IIS sites).</summary>
public sealed class FeatureOptions
{
    public bool Api { get; set; } = true;

    public bool Ingest { get; set; }

    public bool DashboardHub { get; set; } = true;

    /// <summary>Publishes the OpenAPI document at /openapi/v1.json. Off by default outside Development because it describes the whole surface.</summary>
    public bool OpenApi { get; set; }
}

public sealed class AuthOptions
{
    /// <summary>OIDC authority (AD FS or Entra ID). Required outside Development.</summary>
    public string? Authority { get; set; }

    public string? Audience { get; set; }

    public bool RequireHttpsMetadata { get; set; } = true;

    public string RoleClaim { get; set; } = "roles";

    public string RegionClaim { get; set; } = "atm360_region";

    public string VendorClaim { get; set; } = "atm360_vendor";

    /// <summary>Phase 18: the bank codes a user may see in fleet management. With neither this claim nor the all-scope claim, the fleet endpoints show nothing.</summary>
    public string BankClaim { get; set; } = "atm360_bank";

    /// <summary>A claim with the value "true" gives access to every ATM. Without it a user sees only the regions and vendors in their claims, and with neither sees nothing.</summary>
    public string AllScopeClaim { get; set; } = "atm360_scope_all";

    public string UserNameClaim { get; set; } = "preferred_username";

    /// <summary>Development and tests only: validate tokens against this symmetric key instead of an authority. Startup fails if it is set outside Development.</summary>
    public string? DevelopmentSigningKey { get; set; }

    /// <summary>Regular expression applied to the agent certificate subject; group 1 is the terminal id.</summary>
    public string AgentSubjectPattern { get; set; } = @"CN=([^,]+)";

    /// <summary>
    /// How the agent certificate's revocation is checked: <c>Online</c> (default: the server must reach the CRL or OCSP address in the certificate),
    /// <c>Offline</c> (only a CRL already cached on the server) or <c>NoCheck</c>. A private CA whose certificates carry no revocation address, or a
    /// server that cannot reach it, fails every agent under <c>Online</c>; choose the weaker mode only knowing what that gives up.
    /// </summary>
    public string AgentRevocationMode { get; set; } = "Online";

    public static bool TryParseRevocationMode(string? value, out System.Security.Cryptography.X509Certificates.X509RevocationMode mode)
    {
        mode = System.Security.Cryptography.X509Certificates.X509RevocationMode.Online;
        switch (value?.Trim().ToLowerInvariant())
        {
            case null or "" or "online":
                return true;
            case "offline":
                mode = System.Security.Cryptography.X509Certificates.X509RevocationMode.Offline;
                return true;
            case "nocheck":
                mode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
                return true;
            default:
                return false;
        }
    }
}

public sealed class IngestOptions
{
    public int MaxBatchSize { get; set; } = 1000;

    public int MaxEventAgeDays { get; set; } = 30;

    public int MaxFutureMinutes { get; set; } = 5;

    public int RequestsPerMinutePerTerminal { get; set; } = 600;

    /// <summary>Terminal ids (certificate identities) that may label cash data as Test. Empty by default: nobody can.</summary>
    public string[] CashTestSourceTerminals { get; set; } = [];
}

public sealed class AlertOptions
{
    public int MaxSuppressionHours { get; set; } = 168;
}

public sealed class PagingOptions
{
    public int DefaultPageSize { get; set; } = 50;

    public int MaxPageSize { get; set; } = 200;

    public int MaxEventWindowDays { get; set; } = 31;

    public int DefaultEventWindowHours { get; set; } = 24;
}

public sealed class ApiOptions
{
    public const string SectionName = "Api";

    public FeatureOptions Features { get; set; } = new();

    public AuthOptions Auth { get; set; } = new();

    public IngestOptions Ingest { get; set; } = new();

    public AlertOptions Alerts { get; set; } = new();

    public PagingOptions Paging { get; set; } = new();

    public int RequestsPerMinutePerUser { get; set; } = 600;

    public int FleetSummaryCacheSeconds { get; set; } = 5;

    /// <summary>Optional directory for a rolling log file. Empty means the standard ASP.NET logging providers only.</summary>
    public string? LogDirectory { get; set; }
}
