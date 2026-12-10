namespace Atm360.Health.Engine;

/// <summary>Configuration section "HealthScoring". Off by default.</summary>
public sealed class HealthScoringOptions
{
    public const string SectionName = "HealthScoring";

    public bool Enabled { get; set; }

    /// <summary>How often every active ATM is scored.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>ATMs read and written per round trip.</summary>
    public int PageSize { get; set; } = 1000;

    /// <summary>An unchanged score is written again only this often, so CalculatedUtc says "confirmed within this long" without an update per ATM per cycle.</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>A history row is written when the band changes, when the score moves by <see cref="HistoryMinDelta"/>, or at least this often.</summary>
    public TimeSpan HistoryInterval { get; set; } = TimeSpan.FromMinutes(15);

    public int HistoryMinDelta { get; set; } = 5;

    public Atm360.Health.HealthOptions Scoring { get; set; } = new();

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>(Scoring.Validate());
        if (Interval < TimeSpan.FromSeconds(1) || RefreshInterval < Interval || HistoryInterval < Interval)
        {
            e.Add("Interval must be at least 1 s, and RefreshInterval and HistoryInterval must not be shorter than it.");
        }

        if (PageSize is < 10 or > 10_000)
        {
            e.Add("PageSize must be 10 to 10000.");
        }

        if (HistoryMinDelta is < 1 or > 100)
        {
            e.Add("HistoryMinDelta must be 1 to 100.");
        }

        return e;
    }
}
