namespace Atm360.Web.State;

/// <summary>Per-circuit UI preferences and the global filters in the header. Held in memory only; nothing sensitive.</summary>
public sealed class UiState
{
    public bool Dark { get; private set; }

    public int RefreshSeconds { get; private set; } = 30;

    public string? Vendor { get; private set; }

    public string? Region { get; private set; }

    public string? Connectivity { get; private set; }

    public string? Health { get; private set; }

    public string? Search { get; private set; }

    public DateTimeOffset? LastRefreshUtc { get; private set; }

    public event Action? Changed;

    /// <summary>Raised on a successful page load. Separate from Changed so a refresh cannot trigger a refresh.</summary>
    public event Action? Refreshed;

    public void Init(int refreshSeconds) => RefreshSeconds = refreshSeconds;

    public void SetDark(bool v) => Update(() => Dark = v);

    public void SetRefresh(int seconds) => Update(() => RefreshSeconds = seconds);

    public void SetFilters(string? vendor, string? region, string? connectivity, string? health, string? search) =>
        Update(() => (Vendor, Region, Connectivity, Health, Search) = (Norm(vendor), Norm(region), Norm(connectivity), Norm(health), Norm(search)));

    public void MarkRefreshed(DateTimeOffset at)
    {
        LastRefreshUtc = at;
        Refreshed?.Invoke();
    }

    public bool HasFilters => Vendor is not null || Region is not null || Connectivity is not null || Health is not null || Search is not null;

    private static string? Norm(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private void Update(Action a)
    {
        a();
        Changed?.Invoke();
    }
}
