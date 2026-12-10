using System.Collections.ObjectModel;
using Atm360.Api.Contracts;
using Atm360.Dashboard.Core.Api;
using Atm360.Dashboard.Core.Auth;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Atm360.Dashboard.Core.ViewModels;

public sealed partial class AlertsViewModel(IDashboardApi api, Func<UserInfo> user, IUiDispatcher ui) : PageViewModel
{
    public override string Title => "Alerts";

    public ObservableCollection<AlertDto> Items { get; } = [];

    /// <summary>Live, All, or a state name.</summary>
    [ObservableProperty]
    private string _stateFilter = "Live";

    [ObservableProperty]
    private string? _minSeverity;

    [ObservableProperty]
    private int _page = 1;

    [ObservableProperty]
    private int _total;

    public int PageSize { get; set; } = 50;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcknowledgeCommand), nameof(ResolveCommand), nameof(SuppressCommand), nameof(UnsuppressCommand), nameof(ReopenCommand))]
    private AlertDto? _selected;

    [ObservableProperty]
    private IReadOnlyList<AlertHistoryDto> _selectedHistory = [];

    /// <summary>Free text for the command about to run: the note, or the reason for resolve and suppress.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ResolveCommand), nameof(SuppressCommand))]
    private string _commandText = string.Empty;

    [ObservableProperty]
    private double _suppressHours = 4;

    [ObservableProperty]
    private string? _commandMessage;

    public override Task LoadAsync(CancellationToken ct) => RunAsync(async () =>
    {
        var token = CurrentLoad;
        var keep = Selected?.AlertId;
        var r = await api.ListAlertsAsync(new AlertQuery(StateFilter, MinSeverity, Page: Page, PageSize: PageSize), ct);
        if (!IsLatest(token) || !Accept(r))
        {
            return;
        }

        Items.Clear();
        foreach (var a in r.Value!.Items)
        {
            Items.Add(a);
        }

        Total = r.Value.Total;
        Selected = keep is null ? null : Items.FirstOrDefault(a => a.AlertId == keep);
    });

    partial void OnSelectedChanged(AlertDto? oldValue, AlertDto? newValue)
    {
        var value = newValue;
        if (oldValue?.AlertId != value?.AlertId)
        {
            CommandMessage = null;   // a message about one alert must not follow the user to another
            SelectedHistory = [];
        }

        if (value is not null)
        {
            _ = LoadHistoryAsync(value.AlertId);
        }
    }

    private async Task LoadHistoryAsync(Guid id)
    {
        var r = await api.GetAlertAsync(id, CancellationToken.None);
        if (r.IsOk && Selected?.AlertId == id)
        {
            SelectedHistory = r.Value!.History;
            ApplyUpdate(r.Value.Alert);
        }
    }

    /// <summary>A live change from the hub. Updates the row in place, adds it if it matches the filter, removes it if it no longer does.</summary>
    public void OnAlertChanged(AlertDto alert) => ui.Post(() =>
    {
        if (Page != 1 && Items.All(a => a.AlertId != alert.AlertId))
        {
            return;   // new alerts only appear on the first page; the user is reading another one
        }

        ApplyUpdate(alert);
    });

    private void ApplyUpdate(AlertDto alert)
    {
        var index = Items.ToList().FindIndex(a => a.AlertId == alert.AlertId);
        var matches = Matches(alert);
        if (index >= 0)
        {
            var wasSelected = Selected?.AlertId == alert.AlertId;
            if (matches)
            {
                Items[index] = alert;
                if (wasSelected)
                {
                    Selected = alert;
                }
            }
            else
            {
                Items.RemoveAt(index);
                Total = Math.Max(0, Total - 1);
                if (wasSelected)
                {
                    Selected = null;
                }
            }
        }
        else if (matches)
        {
            // keep the list ordered the way the server returns it: severity, then most recent
            var rank = RefNames.SeverityLevel.TryParse(alert.Severity, out var s) ? s : 0;
            var at = Items.ToList().FindIndex(a => (RefNames.SeverityLevel.TryParse(a.Severity, out var x) ? x : 0) < rank
                || ((RefNames.SeverityLevel.TryParse(a.Severity, out var y) ? y : 0) == rank && a.LastSeenUtc < alert.LastSeenUtc));
            Items.Insert(at < 0 ? Items.Count : at, alert);
            Total++;
        }
    }

    private bool Matches(AlertDto a)
    {
        var live = a.State is "Open" or "Acknowledged" or "Suppressed";
        var stateOk = StateFilter switch
        {
            "Live" => live,
            "All" => true,
            var s => string.Equals(a.State, s, StringComparison.OrdinalIgnoreCase),
        };
        var sevOk = MinSeverity is null || !RefNames.SeverityLevel.TryParse(MinSeverity, out var min) || (RefNames.SeverityLevel.TryParse(a.Severity, out var v) && v >= min);
        return stateOk && sevOk;
    }

    private bool Can(Func<UserInfo, bool> role, params string[] states) => Selected is { } a && states.Contains(a.State) && role(user());

    private bool CanAcknowledge() => Can(u => u.CanOperate, "Open");

    private bool CanResolve() => Can(u => u.CanOperate, "Open", "Acknowledged", "Suppressed") && !string.IsNullOrWhiteSpace(CommandText);

    private bool CanSuppress() => Can(u => u.CanSupervise, "Open", "Acknowledged", "Suppressed") && !string.IsNullOrWhiteSpace(CommandText) && SuppressHours > 0;

    private bool CanUnsuppress() => Can(u => u.CanSupervise, "Suppressed");

    private bool CanReopen() => Can(u => u.CanSupervise, "Resolved");

    [RelayCommand(CanExecute = nameof(CanAcknowledge))]
    private Task AcknowledgeAsync() => Run(AlertCommand.Acknowledge, string.IsNullOrWhiteSpace(CommandText) ? null : CommandText, null);

    [RelayCommand(CanExecute = nameof(CanResolve))]
    private Task ResolveAsync() => Run(AlertCommand.Resolve, CommandText, null);

    [RelayCommand(CanExecute = nameof(CanSuppress))]
    private Task SuppressAsync() => Run(AlertCommand.Suppress, CommandText, DateTimeOffset.UtcNow.AddHours(SuppressHours));

    [RelayCommand(CanExecute = nameof(CanUnsuppress))]
    private Task UnsuppressAsync() => Run(AlertCommand.Unsuppress, null, null);

    [RelayCommand(CanExecute = nameof(CanReopen))]
    private Task ReopenAsync() => Run(AlertCommand.Reopen, string.IsNullOrWhiteSpace(CommandText) ? null : CommandText, null);

    private async Task Run(AlertCommand command, string? text, DateTimeOffset? until)
    {
        if (Selected is not { } a)
        {
            return;
        }

        CommandMessage = null;
        var r = await api.ExecuteAlertCommandAsync(a.AlertId, command, a.ETag, text, until, CancellationToken.None);
        if (r.IsOk)
        {
            CommandText = string.Empty;
            ApplyUpdate(r.Value!);
            Selected = Items.FirstOrDefault(x => x.AlertId == r.Value!.AlertId);
            await ReloadSelectedAsync();
            return;
        }

        var message = r.Outcome switch
        {
            ApiOutcome.PreconditionFailed => "Someone else changed this alert first. It has been reloaded; check it and try again.",
            ApiOutcome.Conflict => r.DisplayMessage + " The alert has been reloaded.",
            _ => r.DisplayMessage,
        };
        if (r.Outcome is ApiOutcome.PreconditionFailed or ApiOutcome.Conflict or ApiOutcome.NotFound)
        {
            await ReloadSelectedAsync();
        }

        CommandMessage = message;   // set last: reloading may drop the alert from the list, and the user still needs to be told why
    }

    private async Task ReloadSelectedAsync()
    {
        if (Selected is not { } a)
        {
            return;
        }

        var r = await api.GetAlertAsync(a.AlertId, CancellationToken.None);
        if (r.IsOk)
        {
            SelectedHistory = r.Value!.History;
            ApplyUpdate(r.Value.Alert);
            Selected = Items.FirstOrDefault(x => x.AlertId == a.AlertId);
        }
        else if (r.Outcome == ApiOutcome.NotFound)
        {
            Items.Remove(a);
            Selected = null;
        }

        NotifyCommands();
    }

    private void NotifyCommands()
    {
        AcknowledgeCommand.NotifyCanExecuteChanged();
        ResolveCommand.NotifyCanExecuteChanged();
        SuppressCommand.NotifyCanExecuteChanged();
        UnsuppressCommand.NotifyCanExecuteChanged();
        ReopenCommand.NotifyCanExecuteChanged();
    }

    partial void OnStateFilterChanged(string value) => Page = 1;

    partial void OnMinSeverityChanged(string? value) => Page = 1;
}
