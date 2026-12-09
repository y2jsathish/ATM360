using System.Collections.ObjectModel;
using Atm360.Api.Contracts;
using Atm360.Dashboard.Core.Api;
using Atm360.Dashboard.Core.Auth;
using Atm360.Dashboard.Core.Live;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Atm360.Dashboard.Core.ViewModels;

public sealed partial class FleetViewModel(IDashboardApi api) : PageViewModel
{
    public override string Title => "Fleet";

    [ObservableProperty]
    private FleetSummaryDto? _summary;

    public override async Task LoadAsync(CancellationToken ct)
    {
        await RunAsync(async () =>
        {
            var token = CurrentLoad;
            var r = await api.GetFleetSummaryAsync(ct);
            if (IsLatest(token) && Accept(r))
            {
                Summary = r.Value;
            }
        });
    }
}

public sealed partial class CashAttentionViewModel(IDashboardApi api) : PageViewModel
{
    public override string Title => "Cash";

    public ObservableCollection<CashAttentionDto> Items { get; } = [];

    public override async Task LoadAsync(CancellationToken ct)
    {
        await RunAsync(async () =>
        {
            var token = CurrentLoad;
            var r = await api.GetCashAttentionAsync(ct);
            if (IsLatest(token) && Accept(r))
            {
                Items.Clear();
                foreach (var i in r.Value!)
                {
                    Items.Add(i);
                }
            }
        });
    }
}

public sealed partial class AtmListViewModel(IDashboardApi api, Action<string> openAtm) : PageViewModel
{
    public override string Title => "ATMs";

    public ObservableCollection<AtmSummaryDto> Items { get; } = [];

    /// <summary>Filter lists offered to the user come from the reference endpoint's names; empty means "any".</summary>
    [ObservableProperty]
    private string? _search;

    [ObservableProperty]
    private string? _operational;

    [ObservableProperty]
    private string? _connectivity;

    [ObservableProperty]
    private string? _health;

    [ObservableProperty]
    private string? _vendor;

    [ObservableProperty]
    private int _page = 1;

    [ObservableProperty]
    private int _total;

    public int PageSize { get; set; } = 50;

    public int PageCount => Math.Max(1, (Total + PageSize - 1) / PageSize);

    [ObservableProperty]
    private AtmSummaryDto? _selected;

    public override Task LoadAsync(CancellationToken ct) => RunAsync(async () =>
    {
        var token = CurrentLoad;
        var q = new AtmQuery(null, Vendor, Operational, Connectivity, Health, Search, Page, PageSize);
        var r = await api.ListAtmsAsync(q, ct);
        if (!IsLatest(token) || !Accept(r))
        {
            return;
        }

        Items.Clear();
        foreach (var i in r.Value!.Items)
        {
            Items.Add(i);
        }

        Total = r.Value.Total;
        OnPropertyChanged(nameof(PageCount));
        NextPageCommand.NotifyCanExecuteChanged();
        PreviousPageCommand.NotifyCanExecuteChanged();
    });

    /// <summary>Applies new filters from page 1.</summary>
    [RelayCommand]
    private Task ApplyFiltersAsync()
    {
        Page = 1;
        return LoadAsync(CancellationToken.None);
    }

    [RelayCommand]
    private Task ClearFiltersAsync()
    {
        Search = Operational = Connectivity = Health = Vendor = null;
        return ApplyFiltersAsync();
    }

    [RelayCommand(CanExecute = nameof(CanNext))]
    private Task NextPageAsync()
    {
        Page++;
        return LoadAsync(CancellationToken.None);
    }

    private bool CanNext() => Page < PageCount;

    [RelayCommand(CanExecute = nameof(CanPrevious))]
    private Task PreviousPageAsync()
    {
        Page--;
        return LoadAsync(CancellationToken.None);
    }

    private bool CanPrevious() => Page > 1;

    [RelayCommand]
    private void Open(AtmSummaryDto? atm)
    {
        if (atm is not null)
        {
            openAtm(atm.TerminalId);
        }
    }
}

public sealed partial class AtmDetailViewModel(IDashboardApi api, IDashboardLive live, IUiDispatcher ui) : PageViewModel
{
    public const int MaxEvents = 500;

    private string? _terminalId;
    private string? _nextCursor;

    public override string Title => _terminalId is null ? "ATM" : _terminalId;

    public string? TerminalId => _terminalId;

    [ObservableProperty]
    private AtmDetailDto? _detail;

    [ObservableProperty]
    private bool _hasMoreEvents;

    [ObservableProperty]
    private string? _minSeverity;

    public ObservableCollection<EventDto> Events { get; } = [];

    public ObservableCollection<HealthPointDto> HealthHistory { get; } = [];

    /// <summary>Opens a terminal: loads it and subscribes to its live events. Opening another one first leaves the previous group.</summary>
    public async Task OpenAsync(string terminalId, CancellationToken ct)
    {
        await CloseAsync();
        _terminalId = terminalId;
        OnPropertyChanged(nameof(Title));
        Detail = null;
        Events.Clear();
        HealthHistory.Clear();
        live.EventsAccepted += OnEvents;
        try
        {
            await live.JoinAtmAsync(terminalId, ct);
        }
        catch (Exception ex) when (ex is Microsoft.AspNetCore.SignalR.HubException or InvalidOperationException)
        {
            // The page still works by refreshing; only the live feed is missing.
        }

        await LoadAsync(ct);
    }

    public async Task CloseAsync()
    {
        live.EventsAccepted -= OnEvents;
        var t = _terminalId;
        _terminalId = null;
        if (t is not null)
        {
            try
            {
                await live.LeaveAtmAsync(t, CancellationToken.None);
            }
            catch (Exception ex) when (ex is Microsoft.AspNetCore.SignalR.HubException or InvalidOperationException)
            {
                // nothing to leave if the connection is gone
            }
        }
    }

    public override Task LoadAsync(CancellationToken ct) => RunAsync(async () =>
    {
        if (_terminalId is not { } t)
        {
            return;
        }

        var token = CurrentLoad;
        var detail = api.GetAtmAsync(t, ct);
        var events = api.GetEventsAsync(t, new EventQuery(MinSeverity: MinSeverity, Limit: 50), ct);
        var health = api.GetHealthHistoryAsync(t, DateTimeOffset.UtcNow.AddDays(-2), ct);
        await Task.WhenAll(detail, events, health);
        if (!IsLatest(token) || _terminalId != t || !Accept(await detail))
        {
            return;
        }

        Detail = (await detail).Value;
        var ev = await events;
        if (ev.IsOk)
        {
            Events.Clear();
            foreach (var e in ev.Value!.Items)
            {
                Events.Add(e);
            }

            _nextCursor = ev.Value.NextCursor;
            HasMoreEvents = _nextCursor is not null;
        }

        var h = await health;
        if (h.IsOk)
        {
            HealthHistory.Clear();
            foreach (var p in h.Value!)
            {
                HealthHistory.Add(p);
            }
        }
    });

    [RelayCommand]
    private async Task LoadMoreEventsAsync()
    {
        if (_terminalId is not { } t || _nextCursor is null)
        {
            return;
        }

        var r = await api.GetEventsAsync(t, new EventQuery(MinSeverity: MinSeverity, Limit: 50, Cursor: _nextCursor), CancellationToken.None);
        if (_terminalId != t || !Accept(r))
        {
            return;
        }

        var seen = Events.Select(e => e.EventId).ToHashSet();
        foreach (var e in r.Value!.Items.Where(e => !seen.Contains(e.EventId)))
        {
            Events.Add(e);
        }

        _nextCursor = r.Value.NextCursor;
        HasMoreEvents = _nextCursor is not null;
    }

    private void OnEvents(IReadOnlyList<EventDto> batch) => ui.Post(() =>
    {
        if (_terminalId is not { } t)
        {
            return;
        }

        var seen = Events.Select(e => e.EventId).ToHashSet();
        var minRank = MinSeverity is null ? 0 : RefNames.SeverityLevel.TryParse(MinSeverity, out var s) ? s : 0;
        foreach (var e in batch.Where(e => string.Equals(e.TerminalId, t, StringComparison.OrdinalIgnoreCase) && !seen.Contains(e.EventId))
                     .Where(e => RefNames.SeverityLevel.TryParse(e.Severity, out var sv) && sv >= minRank)
                     .OrderBy(e => e.OccurredUtc).ThenBy(e => e.Sequence))
        {
            Events.Insert(0, e);   // newest first, like the REST history
        }

        while (Events.Count > MaxEvents)
        {
            Events.RemoveAt(Events.Count - 1);
        }
    });
}
