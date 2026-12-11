using System.Collections.ObjectModel;
using Atm360.Dashboard.Core.Api;
using Atm360.Dashboard.Core.Auth;
using Atm360.Dashboard.Core.Live;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Atm360.Dashboard.Core.ViewModels;

public sealed class DashboardOptions
{
    public Uri ApiBaseUrl { get; set; } = new("https://atm360.example.bank/");

    public int RefreshSeconds { get; set; } = 30;

    public int PageSize { get; set; } = 50;
}

/// <summary>
/// The window's view model: navigation, the signed-in user, the live connection and the refresh loop. Pages are created once and reused, so
/// filters and selections survive navigation.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject, IAsyncDisposable
{
    private readonly IDashboardLive _live;
    private readonly ITokenProvider _tokens;
    private readonly TimeProvider _time;
    private readonly IUiDispatcher _ui;
    private readonly DashboardOptions _options;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public ShellViewModel(IDashboardApi api, IDashboardLive live, ITokenProvider tokens, IUiDispatcher ui, DashboardOptions options, TimeProvider time)
    {
        _live = live;
        _tokens = tokens;
        _ui = ui;
        _time = time;
        _options = options;
        Fleet = new FleetViewModel(api);
        Cash = new CashAttentionViewModel(api);
        Atms = new AtmListViewModel(api, id => _ = OpenAtmAsync(id)) { PageSize = options.PageSize };
        Detail = new AtmDetailViewModel(api, live, ui);
        Alerts = new AlertsViewModel(api, () => User, ui) { PageSize = options.PageSize };
        var pages = new List<PageViewModel> { Fleet, Atms, Alerts, Cash };
        if (api is IOperationsApi ops)
        {
            Operations = new OperationsViewModel(ops, () => User, ui);
            OperationsAnalytics = new OperationsAnalyticsViewModel(ops);
            pages.Add(Operations);
            pages.Add(OperationsAnalytics);
            if (live is ICommandFeed feed)
            {
                feed.CommandChanged += Operations.OnCommandChanged;
            }
        }

        if (api is IFleetManagementApi fleetApi)
        {
            FleetHealth = new FleetHealthViewModel(fleetApi);
            FleetCompliance = new FleetComplianceViewModel(fleetApi);
            FleetCapacity = new FleetCapacityViewModel(fleetApi);
            FleetReports = new FleetReportsViewModel(fleetApi);
            pages.Add(FleetHealth);
            pages.Add(FleetCompliance);
            pages.Add(FleetCapacity);
            pages.Add(FleetReports);
        }

        Pages = pages;
        _current = Fleet;
        _live.StateChanged += s => ui.Post(() => LiveState = s);
        _live.AlertChanged += Alerts.OnAlertChanged;
        _live.Resynchronise += () => ui.Post(() => _ = RefreshAsync());
    }

    public FleetViewModel Fleet { get; }

    public CashAttentionViewModel Cash { get; }

    public AtmListViewModel Atms { get; }

    public AtmDetailViewModel Detail { get; }

    public AlertsViewModel Alerts { get; }

    public OperationsViewModel? Operations { get; }

    public OperationsAnalyticsViewModel? OperationsAnalytics { get; }

    public FleetHealthViewModel? FleetHealth { get; }

    public FleetComplianceViewModel? FleetCompliance { get; }

    public FleetCapacityViewModel? FleetCapacity { get; }

    public FleetReportsViewModel? FleetReports { get; }

    public IReadOnlyList<PageViewModel> Pages { get; }

    /// <summary>The pages the signed-in role is offered. Hiding a page is a convenience; the server enforces access.</summary>
    public IReadOnlyList<PageViewModel> VisiblePages => [.. Pages.Where(p => p.MinimumRank <= User.Rank)];

    [ObservableProperty]
    private PageViewModel _current;

    [ObservableProperty]
    private LiveState _liveState = LiveState.Disconnected;

    [ObservableProperty]
    private UserInfo _user = UserInfo.Anonymous;

    public string LiveText => LiveState switch
    {
        LiveState.Connected => _live.HasFleetFeed ? "Live" : "Live (ATM feeds only; lists refresh every " + _options.RefreshSeconds + " s)",
        LiveState.Connecting => "Connecting",
        LiveState.Reconnecting => "Reconnecting",
        _ => "Offline: refreshing every " + _options.RefreshSeconds + " s",
    };

    partial void OnLiveStateChanged(LiveState value) => OnPropertyChanged(nameof(LiveText));

    partial void OnUserChanged(UserInfo value)
    {
        OnPropertyChanged(nameof(VisiblePages));
        Operations?.RoleChanged();
    }

    public async Task StartAsync(CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        User = UserInfo.FromToken(await _tokens.GetTokenAsync(ct), _time);
        await _live.StartAsync(ct);
        OnPropertyChanged(nameof(LiveText));
        await RefreshAsync();
        _loop = RefreshLoopAsync(_cts.Token);
    }

    [RelayCommand]
    public async Task NavigateAsync(PageViewModel? page)
    {
        if (page is null)
        {
            return;
        }

        if (ReferenceEquals(Current, Detail))
        {
            await Detail.CloseAsync();   // leave the ATM's live group
        }

        Current = page;
        await page.LoadAsync(CancellationToken.None);
    }

    public async Task OpenAtmAsync(string terminalId)
    {
        Current = Detail;
        await Detail.OpenAsync(terminalId, CancellationToken.None);
    }

    [RelayCommand]
    public Task RefreshAsync() => Current.LoadAsync(CancellationToken.None);

    private async Task RefreshLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, _options.RefreshSeconds)), _time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                User = UserInfo.FromToken(await _tokens.GetTokenAsync(ct), _time);
                _ui.Post(() => _ = RefreshAsync());
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        if (_loop is not null)
        {
            await _loop;
        }

        await Detail.CloseAsync();
        await _live.DisposeAsync();
        _cts?.Dispose();
    }
}
