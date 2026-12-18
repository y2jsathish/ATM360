namespace Atm360.Agent.Transport;

/// <summary>Configuration section "Transport". Off by default: an agent without it still monitors and journals, it just does not report.</summary>
public sealed class TransportOptions
{
    public const string SectionName = "Transport";

    public bool Enabled { get; set; }

    /// <summary>Base address of the agent-facing ATM360 site. Must be https.</summary>
    public string ServerUrl { get; set; } = string.Empty;

    /// <summary>The terminal id the server knows this ATM by. It must equal the common name (CN) of the client certificate.</summary>
    public string TerminalId { get; set; } = string.Empty;

    public string CertificateThumbprint { get; set; } = string.Empty;

    public string CertificateStoreLocation { get; set; } = "LocalMachine";

    public string CertificateStoreName { get; set; } = "My";

    /// <summary>
    /// Whether the agent checks the server certificate chain for revocation: Online (default, production), Offline (cached lists only) or NoCheck.
    /// NoCheck exists for a lab whose private CA publishes no revocation list; chain, name and expiry validation stay on. Do not use it in production.
    /// </summary>
    public string RevocationCheck { get; set; } = "Online";

    /// <summary>Events per request. Shrinks automatically if the server rejects a batch, and grows back.</summary>
    public int BatchSize { get; set; } = 200;

    /// <summary>How often an idle sender looks at the journal.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often cash levels are reported (Phase 14). The server keeps one history point per cassette at most every 10 minutes whatever this is.</summary>
    public TimeSpan CashReportInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Publish the cash units of cash-in modules (CIM) to POST /api/v1/ingest/cash-units. Off by default: agent 0.3.x never published them, and the server, the lab database
    /// and the portal should be updated first. Reads nothing new from the device (the CIM units are already read for status); sends no command.
    /// </summary>
    public bool PublishCashAcceptorUnits { get; set; }

    /// <summary>
    /// Label cash reports with source "Live" (the agent read them from the hardware). Off by default: a server without db/34_CashProvenance.sql answers 503 to a report that
    /// carries a source. Turn it on after that script has been applied. Applies to both the dispenser/recycler levels and the CIM units.
    /// </summary>
    public bool SendCashSource { get; set; }

    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan BackoffInitial { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan BackoffMax { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long to wait before trying again after the server refused the certificate or the terminal. These need a person, so retries are slow.</summary>
    public TimeSpan RefusedRetryInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Reported Degraded when events are waiting and nothing has been delivered for this long.</summary>
    public TimeSpan DegradedAfter { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Reported Degraded when the certificate expires within this time.</summary>
    public TimeSpan CertificateWarnBefore { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Where the last acknowledged sequence is kept. Empty means the agent's data directory.</summary>
    public string CheckpointFile { get; set; } = string.Empty;

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!Enabled)
        {
            return errors;
        }

        if (!Uri.TryCreate(ServerUrl, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps)
        {
            errors.Add("Transport:ServerUrl must be an absolute https address.");
        }

        if (string.IsNullOrWhiteSpace(TerminalId) || TerminalId.Trim().Length > 32)
        {
            errors.Add("Transport:TerminalId is required and at most 32 characters.");
        }

        if (CleanThumbprint(CertificateThumbprint).Length is not (40 or 64))
        {
            errors.Add("Transport:CertificateThumbprint must be a 40 (SHA-1) or 64 (SHA-256) character hexadecimal thumbprint.");
        }

        if (!Enum.TryParse<System.Security.Cryptography.X509Certificates.StoreLocation>(CertificateStoreLocation, true, out _))
        {
            errors.Add("Transport:CertificateStoreLocation must be LocalMachine or CurrentUser.");
        }

        if (!Enum.TryParse<System.Security.Cryptography.X509Certificates.StoreName>(CertificateStoreName, true, out _))
        {
            errors.Add("Transport:CertificateStoreName is not a valid store name.");
        }

        if (!Enum.TryParse<System.Security.Cryptography.X509Certificates.X509RevocationMode>(RevocationCheck, true, out _))
        {
            errors.Add("Transport:RevocationCheck must be Online, Offline or NoCheck.");
        }

        if (BatchSize is < 1 or > 1000)
        {
            errors.Add("Transport:BatchSize must be between 1 and 1000.");
        }

        foreach (var (name, v) in new[]
        {
            ("PollInterval", PollInterval), ("CashReportInterval", CashReportInterval), ("HeartbeatInterval", HeartbeatInterval), ("RequestTimeout", RequestTimeout),
            ("BackoffInitial", BackoffInitial), ("BackoffMax", BackoffMax), ("RefusedRetryInterval", RefusedRetryInterval),
        })
        {
            if (v <= TimeSpan.Zero)
            {
                errors.Add($"Transport:{name} must be greater than zero.");
            }
        }

        if (BackoffMax < BackoffInitial)
        {
            errors.Add("Transport:BackoffMax must not be smaller than Transport:BackoffInitial.");
        }

        return errors;
    }

    /// <summary>
    /// Thumbprints copied from the Windows certificate dialog carry an invisible left-to-right mark (U+200E) and spaces, which makes a correct
    /// thumbprint "not found". Remove everything that is not a hexadecimal digit.
    /// </summary>
    public static string CleanThumbprint(string? raw) =>
        new((raw ?? string.Empty).Where(Uri.IsHexDigit).ToArray());
}
