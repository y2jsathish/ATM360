using System.Collections.ObjectModel;
using Atm360.Dashboard.Core.Api;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Atm360.Dashboard.Core.ViewModels;

/// <summary>Shared by the fleet management pages. A missing page usually means the module is switched off on the server, so say that instead of a bare "not found".</summary>
public abstract partial class FleetPageViewModel : PageViewModel
{
    [ObservableProperty]
    private string _bank = string.Empty;

    protected string? BankFilter => string.IsNullOrWhiteSpace(Bank) ? null : Bank.Trim().ToUpperInvariant();

    protected bool AcceptFleet<T>(ApiResult<T> r)
    {
        if (r.Outcome == ApiOutcome.NotFound)
        {
            ErrorMessage = "This part of fleet management is not switched on for this server, or is outside your access.";
            return false;
        }

        return Accept(r);
    }

    protected static string Percent(double? value) => value is { } v ? $"{v:0.##} %" : "no data";
}

/// <summary>Fleet health (18K): the stored live status rolled up by bank, with availability and the longest outages.</summary>
public sealed partial class FleetHealthViewModel(IFleetManagementApi api) : FleetPageViewModel
{
    public override string Title => "Fleet health";

    public override int MinimumRank => 1;

    [ObservableProperty]
    private FleetHealthDto? _report;

    public string AvailabilityText => Percent(Report?.Total.Availability);

    public string CoverageText => Report is null
        ? string.Empty
        : $"{Report.Total.Assets} operational assets. Not counted in availability: {Report.Total.Maintenance} in maintenance, {Report.Total.Unknown} unknown, {Report.Total.NoStatus} with no status, {Report.Total.Unlinked} not linked to a terminal.";

    public string TruncatedText => Report?.Truncated == true ? "The report was cut off at the server's limit. Narrow it by bank." : string.Empty;

    public override async Task LoadAsync(CancellationToken ct)
    {
        await RunAsync(async () =>
        {
            var token = CurrentLoad;
            var r = await api.GetFleetHealthAsync(BankFilter, ct);
            if (IsLatest(token) && AcceptFleet(r))
            {
                Report = r.Value;
                OnPropertyChanged(nameof(AvailabilityText));
                OnPropertyChanged(nameof(CoverageText));
                OnPropertyChanged(nameof(TruncatedText));
            }
        });
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(CancellationToken.None);
}

/// <summary>Compliance (18J): the score, each control, and the worst findings. Controls that could not be checked are shown as such.</summary>
public sealed partial class FleetComplianceViewModel(IFleetManagementApi api) : FleetPageViewModel
{
    public override string Title => "Compliance";

    public override int MinimumRank => 3;

    [ObservableProperty]
    private ComplianceReportDto? _report;

    public string ScoreText => Report is null ? string.Empty : $"{Percent(Report.Score)} across {Report.AssetsChecked} assets";

    public int NotAssessed => Report?.Controls.Count(c => !c.Assessed) ?? 0;

    public string NotAssessedText => NotAssessed == 0 ? string.Empty : $"{NotAssessed} control(s) could not be checked because the module behind them is off. They are not counted as passed.";

    public ObservableCollection<ComplianceFindingDto> Findings { get; } = [];

    public override async Task LoadAsync(CancellationToken ct)
    {
        await RunAsync(async () =>
        {
            var token = CurrentLoad;
            var r = await api.GetComplianceReportAsync(BankFilter, ct);
            if (IsLatest(token) && AcceptFleet(r))
            {
                Report = r.Value;
                Findings.Clear();
                foreach (var f in r.Value!.Findings.Take(200))
                {
                    Findings.Add(f);
                }

                OnPropertyChanged(nameof(ScoreText));
                OnPropertyChanged(nameof(NotAssessed));
                OnPropertyChanged(nameof(NotAssessedText));
            }
        });
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(CancellationToken.None);
}

/// <summary>Capacity planning (18L): what falls due for refresh by quarter against the plan.</summary>
public sealed partial class FleetCapacityViewModel(IFleetManagementApi api) : FleetPageViewModel
{
    public override string Title => "Capacity";

    public override int MinimumRank => 3;

    [ObservableProperty]
    private RefreshForecastDto? _forecast;

    public string SummaryText => Forecast is null ? string.Empty : $"{Forecast.LiveAssets} operational assets. {Forecast.Overdue} are already past refresh age ({Forecast.RefreshAgeYears} years) or vendor end of support.";

    public int UnplannedUnits => Forecast?.Rows.Where(r => r.Gap > 0).Sum(r => r.Gap) ?? 0;

    public override async Task LoadAsync(CancellationToken ct)
    {
        await RunAsync(async () =>
        {
            var token = CurrentLoad;
            var r = await api.GetRefreshForecastAsync(BankFilter, ct);
            if (IsLatest(token) && AcceptFleet(r))
            {
                Forecast = r.Value;
                OnPropertyChanged(nameof(SummaryText));
                OnPropertyChanged(nameof(UnplannedUnits));
            }
        });
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(CancellationToken.None);
}

/// <summary>Reports (18O): run a report from the catalogue and look at the result, and see recent runs. Exports are fetched through the API.</summary>
public sealed partial class FleetReportsViewModel(IFleetManagementApi api) : FleetPageViewModel
{
    public override string Title => "Reports";

    public override int MinimumRank => 3;

    public ObservableCollection<ReportDefinitionDto> Definitions { get; } = [];

    public ObservableCollection<ReportRunDto> Runs { get; } = [];

    [ObservableProperty]
    private ReportDefinitionDto? _selected;

    [ObservableProperty]
    private ReportTableDto? _table;

    /// <summary>The result as rows of cells in column order, so a grid can show any report.</summary>
    public IReadOnlyList<IReadOnlyList<string>> TableRows => Table is null
        ? []
        : [.. Table.Rows.Select(r => (IReadOnlyList<string>)[.. Table.Columns.Select(c => r.TryGetValue(c, out var v) ? v : string.Empty)])];

    public string NotesText => Table is null ? string.Empty : string.Join(" ", Table.Notes) + (Table.Truncated ? " The result was cut off at the server's limit." : string.Empty);

    public override async Task LoadAsync(CancellationToken ct)
    {
        await RunAsync(async () =>
        {
            var token = CurrentLoad;
            var defs = await api.ListReportsAsync(ct);
            if (IsLatest(token) && AcceptFleet(defs))
            {
                Definitions.Clear();
                foreach (var d in defs.Value!)
                {
                    Definitions.Add(d);
                }

                Selected ??= Definitions.FirstOrDefault();
            }

            var runs = await api.ListReportRunsAsync(ct);
            if (IsLatest(token) && runs.IsOk)
            {
                Runs.Clear();
                foreach (var r in runs.Value!.Items.Reverse())
                {
                    Runs.Add(r);
                }
            }
        });
    }

    [RelayCommand]
    private async Task RunSelectedAsync()
    {
        var report = Selected;
        if (report is null)
        {
            ErrorMessage = "Choose a report first.";
            return;
        }

        await RunAsync(async () =>
        {
            var r = await api.RunReportAsync(report.Id, BankFilter, CancellationToken.None);
            if (AcceptFleet(r))
            {
                Table = r.Value;
                OnPropertyChanged(nameof(TableRows));
                OnPropertyChanged(nameof(NotesText));
                var runs = await api.ListReportRunsAsync(CancellationToken.None);
                if (runs.IsOk)
                {
                    Runs.Clear();
                    foreach (var run in runs.Value!.Items.Reverse())
                    {
                        Runs.Add(run);
                    }
                }
            }
        });
    }
}
