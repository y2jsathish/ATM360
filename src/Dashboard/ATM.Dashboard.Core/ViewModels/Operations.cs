using System.Collections.ObjectModel;
using Atm360.Api.Contracts;
using Atm360.Dashboard.Core.Api;
using Atm360.Dashboard.Core.Auth;
using Atm360.OperationsAnalytics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Atm360.Dashboard.Core.ViewModels;

/// <summary>One parameter the chosen command takes, as the operator fills it in. Only parameters the catalogue names are offered, so a free-form value cannot be added.</summary>
public sealed partial class ParameterEntry(string name) : ObservableObject
{
    public string Name { get; } = name;

    [ObservableProperty]
    private string _value = string.Empty;
}

/// <summary>
/// Remote operations: the commands the signed-in role may see, a form to send one of the allow-listed commands, and approve or cancel for the roles that may. The screen only mirrors
/// what the server will allow: the buttons are hidden or disabled by role, but the server decides, and a refusal is shown as its message. Nothing in the form can name a command that is
/// not in the server's catalogue, so no cash, card or PIN function can appear here.
/// </summary>
public sealed partial class OperationsViewModel(IOperationsApi api, Func<UserInfo> user, IUiDispatcher ui) : PageViewModel
{
    public override string Title => "Operations";

    public override int MinimumRank => 1;

    public ObservableCollection<CommandTypeDto> Catalogue { get; } = [];

    public ObservableCollection<CommandDto> Commands { get; } = [];

    public ObservableCollection<ParameterEntry> Parameters { get; } = [];

    [ObservableProperty]
    private CommandTypeDto? _selectedType;

    [ObservableProperty]
    private CommandDto? _selectedCommand;

    [ObservableProperty]
    private string _terminalId = string.Empty;

    [ObservableProperty]
    private string _reason = string.Empty;

    [ObservableProperty]
    private string? _changeTicket;

    [ObservableProperty]
    private string? _statusMessage;

    public bool CanOperate => user().CanOperate;

    public bool CanApprove => user().CanSupervise;

    /// <summary>Tells the operator what will happen before they send: who has to approve. Empty until a command is chosen.</summary>
    public string ConfirmationText => SelectedType is null
        ? string.Empty
        : SelectedType.ApprovalsRequired == 0
            ? $"{SelectedType.Title} runs without further approval. It only reads data from the ATM."
            : $"{SelectedType.Title} needs approval from {SelectedType.ApprovalsRequired} supervisor{(SelectedType.ApprovalsRequired == 1 ? string.Empty : "s")} other than you before it runs, and restarts the named software on the ATM.";

    partial void OnSelectedTypeChanged(CommandTypeDto? value)
    {
        Parameters.Clear();
        foreach (var p in value?.Parameters ?? [])
        {
            Parameters.Add(new ParameterEntry(p));
        }

        OnPropertyChanged(nameof(ConfirmationText));
        SubmitCommand.NotifyCanExecuteChanged();
    }

    partial void OnTerminalIdChanged(string value) => SubmitCommand.NotifyCanExecuteChanged();

    partial void OnReasonChanged(string value) => SubmitCommand.NotifyCanExecuteChanged();

    partial void OnSelectedCommandChanged(CommandDto? value)
    {
        ApproveSelectedCommand.NotifyCanExecuteChanged();
        CancelSelectedCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Called when the signed-in user changes, so the buttons follow the role.</summary>
    public void RoleChanged()
    {
        OnPropertyChanged(nameof(CanOperate));
        OnPropertyChanged(nameof(CanApprove));
        SubmitCommand.NotifyCanExecuteChanged();
        ApproveSelectedCommand.NotifyCanExecuteChanged();
        CancelSelectedCommand.NotifyCanExecuteChanged();
    }

    public override async Task LoadAsync(CancellationToken ct)
    {
        await RunAsync(async () =>
        {
            var token = CurrentLoad;
            var cat = await api.GetCatalogueAsync(ct);
            var list = await api.ListCommandsAsync(null, null, 100, ct);
            if (!IsLatest(token))
            {
                return;
            }

            if (Accept(cat))
            {
                var keep = SelectedType?.Type;
                Catalogue.Clear();
                foreach (var c in cat.Value!.Where(c => c.Enabled))
                {
                    Catalogue.Add(c);
                }

                SelectedType = Catalogue.FirstOrDefault(c => c.Type == keep) ?? SelectedType;
            }

            if (Accept(list))
            {
                Commands.Clear();
                foreach (var c in list.Value!.OrderByDescending(c => c.CreatedUtc))
                {
                    Commands.Add(c);
                }
            }
        });
    }

    private bool CanSubmit() => CanOperate && SelectedType is not null && !string.IsNullOrWhiteSpace(TerminalId) && !string.IsNullOrWhiteSpace(Reason);

    [RelayCommand(CanExecute = nameof(CanSubmit))]
    private async Task SubmitAsync()
    {
        var type = SelectedType!;
        var parameters = Parameters.Where(p => !string.IsNullOrWhiteSpace(p.Value)).ToDictionary(p => p.Name, p => p.Value.Trim());
        var key = Guid.NewGuid().ToString("N");
        var r = await api.SubmitCommandAsync(new SubmitCommandRequest(TerminalId.Trim(), type.Type, parameters, Reason.Trim(), key, string.IsNullOrWhiteSpace(ChangeTicket) ? null : ChangeTicket.Trim()), CancellationToken.None);
        if (Accept(r))
        {
            Upsert(r.Value!);
            StatusMessage = r.Value!.State == "Pending" && r.Value.ApprovalsRequired > 0
                ? $"{type.Title} for {r.Value.TerminalId} is waiting for {r.Value.ApprovalsRequired} approval(s)."
                : $"{type.Title} for {r.Value.TerminalId} was sent.";
            Reason = string.Empty;
            ChangeTicket = null;
        }
    }

    private bool CanApproveSelected() =>
        CanApprove && SelectedCommand is { State: "Pending" } c && c.Approvals.Count < c.ApprovalsRequired
        && !string.Equals(c.RequestedBy, user().Name, StringComparison.OrdinalIgnoreCase)
        && !c.Approvals.Any(a => string.Equals(a.Approver, user().Name, StringComparison.OrdinalIgnoreCase));

    [RelayCommand(CanExecute = nameof(CanApproveSelected))]
    private async Task ApproveSelectedAsync()
    {
        var c = SelectedCommand!;
        var r = await api.ApproveCommandAsync(c.Id, null, CancellationToken.None);
        if (Accept(r))
        {
            Upsert(r.Value!);
            StatusMessage = $"You approved {c.Type} for {c.TerminalId}.";
        }
    }

    private bool CanCancelSelected() => CanOperate && SelectedCommand is { State: "Pending" or "Accepted" };

    [RelayCommand(CanExecute = nameof(CanCancelSelected))]
    private async Task CancelSelectedAsync()
    {
        var c = SelectedCommand!;
        var r = await api.CancelCommandAsync(c.Id, "Canceled from the dashboard", CancellationToken.None);
        if (Accept(r))
        {
            Upsert(r.Value!);
            StatusMessage = $"{c.Type} for {c.TerminalId} was canceled.";
        }
    }

    /// <summary>A command was created or changed (live push or an action of this user).</summary>
    public void OnCommandChanged(CommandDto c) => ui.Post(() => Upsert(c));

    private void Upsert(CommandDto c)
    {
        var i = Commands.ToList().FindIndex(x => x.Id == c.Id);
        var wasSelected = SelectedCommand?.Id == c.Id;
        if (i >= 0)
        {
            Commands[i] = c;
        }
        else
        {
            Commands.Insert(0, c);
        }

        if (wasSelected)
        {
            SelectedCommand = c;
        }

        ApproveSelectedCommand.NotifyCanExecuteChanged();
        CancelSelectedCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>Operational analytics for supervisors. The numbers come from the server, which limits them to the viewer's scope.</summary>
public sealed partial class OperationsAnalyticsViewModel(IOperationsApi api) : PageViewModel
{
    public override string Title => "Analytics";

    public override int MinimumRank => 3;

    public IReadOnlyList<int> DayChoices { get; } = [7, 30, 90];

    [ObservableProperty]
    private int _days = 30;

    [ObservableProperty]
    private OperationsAnalyticsReport? _report;

    partial void OnDaysChanged(int value) => _ = LoadAsync(CancellationToken.None);

    public string MttrText => Report?.Mttr.MeanMinutes is { } m ? $"{m:0.#} min (median {Report.Mttr.MedianMinutes:0.#}, {Report.Mttr.Samples} resolved)" : "no resolved incidents";

    public string MtbfText => Report?.MtbfHours is { } h ? $"{h:0.#} h" : "not enough repeat incidents";

    public string CommandSuccessText => Percent(Report?.CommandSuccess);

    public string RecoveryText => Percent(Report?.RecoveryRate);

    public string AutoHealText => Report?.AutoHeal.SuccessPercent is { } p ? $"{p:0.#} % ({Report.AutoHeal.Healed} healed, {Report.AutoHeal.Escalated} escalated)" : "no automatic recoveries yet";

    public string StabilityText => Report is null ? string.Empty : $"{Report.AgentStability.TotalCrashes} unclean agent restarts on {Report.AgentStability.AtmsWithCrashes} ATMs";

    private static string Percent(RateResult? r) => r?.Percent is { } p ? $"{p:0.#} % ({r.Successes} of {r.Total})" : "no data";

    public override async Task LoadAsync(CancellationToken ct)
    {
        await RunAsync(async () =>
        {
            var token = CurrentLoad;
            var r = await api.GetAnalyticsAsync(Days, ct);
            if (IsLatest(token) && Accept(r))
            {
                Report = r.Value;
                foreach (var n in new[] { nameof(MttrText), nameof(MtbfText), nameof(CommandSuccessText), nameof(RecoveryText), nameof(AutoHealText), nameof(StabilityText) })
                {
                    OnPropertyChanged(n);
                }
            }
        });
    }
}
