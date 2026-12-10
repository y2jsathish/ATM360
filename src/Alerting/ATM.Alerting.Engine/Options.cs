namespace Atm360.Alerting.Engine;

/// <summary>Configuration section "Alerting". Off by default.</summary>
public sealed class AlertingOptions
{
    public const string SectionName = "Alerting";

    public bool Enabled { get; set; }

    /// <summary>Row of alr.EngineCheckpoint this engine reads from. Only tests change it, to run an engine beside the real one.</summary>
    public string CheckpointName { get; set; } = "AlertEngine";

    /// <summary>How long the engine waits after an event arrives before reading it, so transactions that commit slightly out of order are not skipped.</summary>
    public TimeSpan SettleDelay { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    public int BatchSize { get; set; } = 500;

    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan SilentSweepInterval { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan CacheRefresh { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Events older than this when first seen are recorded but not announced.</summary>
    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// If at least this share of active ATMs (and at least <see cref="MassSilenceMinimum"/>) is silent at once, the cause is almost certainly the server or the
    /// network, not the ATMs. No ATM-offline alerts are raised until it passes.
    /// </summary>
    public double MassSilenceFraction { get; set; } = 0.3;

    public int MassSilenceMinimum { get; set; } = 20;

    public DispatchOptions Dispatch { get; set; } = new();

    public SmtpOptions Smtp { get; set; } = new();

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (!Enabled)
        {
            return e;
        }

        Positive(e, nameof(PollInterval), PollInterval);
        Positive(e, nameof(SweepInterval), SweepInterval);
        Positive(e, nameof(SilentSweepInterval), SilentSweepInterval);
        Positive(e, nameof(CacheRefresh), CacheRefresh);
        if (SettleDelay < TimeSpan.Zero)
        {
            e.Add("Alerting:SettleDelay must not be negative.");
        }

        if (BatchSize is < 1 or > 5000)
        {
            e.Add("Alerting:BatchSize must be 1 to 5000.");
        }

        if (MassSilenceFraction is <= 0 or > 1)
        {
            e.Add("Alerting:MassSilenceFraction must be above 0 and at most 1.");
        }

        if (Dispatch.MaxAttempts < 1)
        {
            e.Add("Alerting:Dispatch:MaxAttempts must be at least 1.");
        }

        if (Dispatch.Parallelism is < 1 or > 32)
        {
            e.Add("Alerting:Dispatch:Parallelism must be 1 to 32.");
        }

        return e;
    }

    private static void Positive(List<string> e, string name, TimeSpan value)
    {
        if (value <= TimeSpan.Zero)
        {
            e.Add($"Alerting:{name} must be positive.");
        }
    }
}

public sealed class DispatchOptions
{
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    public int BatchSize { get; set; } = 25;

    public int Parallelism { get; set; } = 4;

    public int MaxAttempts { get; set; } = 8;

    public TimeSpan InitialDelay { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>A claimed notification that is not completed within this time is claimed again (the sender crashed).</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(2);

    public TimeSpan WebhookTimeout { get; set; } = TimeSpan.FromSeconds(15);
}

/// <summary>SMTP settings. The password is read from the environment or vault (Alerting:Smtp:Password), never from a database table.</summary>
public sealed class SmtpOptions
{
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 587;

    public bool UseSsl { get; set; } = true;

    public string From { get; set; } = string.Empty;

    public string UserName { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;
}
