using Atm360.Api.Contracts;
using Atm360.Dashboard.Core.Api;
using Atm360.Dashboard.Core.Auth;
using Atm360.Dashboard.Core.Live;
using Atm360.Dashboard.Core.ViewModels;

namespace Atm360.Dashboard.Tests;

public sealed class FakeFleet : IFleetManagementApi
{
    public ApiOutcome Outcome { get; set; } = ApiOutcome.Ok;
    public List<string?> Banks { get; } = [];
    public List<string> Ran { get; } = [];

    private static readonly HealthCountsDto Counts = new(10, 6, 1, 1, 1, 0, 1, 0, 0, 0, 87.5);

    private ApiResult<T> Make<T>(T value) => Outcome == ApiOutcome.Ok ? ApiResult<T>.Ok(value) : new ApiResult<T>(Outcome);

    public Task<ApiResult<FleetHealthDto>> GetFleetHealthAsync(string? bank, CancellationToken ct)
    {
        Banks.Add(bank);
        return Task.FromResult(Make(new FleetHealthDto(DateTimeOffset.UtcNow, false, Counts, [new HealthGroupDto("B1", Counts)], [], [], [])));
    }

    public Task<ApiResult<ComplianceReportDto>> GetComplianceReportAsync(string? bank, CancellationToken ct)
    {
        Banks.Add(bank);
        var controls = new List<ComplianceControlDto>
        {
            new("INV-001", "Hardware inventory present", "High", true, 8, 2, 0),
            new("CERT-001", "Certificates valid", "High", false, 0, 0, 0),
        };
        return Task.FromResult(Make(new ComplianceReportDto(DateTimeOffset.UtcNow, 10, false, 80, controls, new Dictionary<string, double?>(), [new ComplianceFindingDto(Guid.NewGuid(), "INV-001", "High", "No inventory")])));
    }

    public Task<ApiResult<RefreshForecastDto>> GetRefreshForecastAsync(string? bank, CancellationToken ct)
    {
        Banks.Add(bank);
        return Task.FromResult(Make(new RefreshForecastDto(DateTimeOffset.UtcNow, 7, 10, 2, [new RefreshRowDto("2027-Q1", "B1", 5, 3, 2, 2, 3), new RefreshRowDto("2027-Q2", "B1", 1, 1, 0, 4, -3)])));
    }

    public Task<ApiResult<IReadOnlyList<ReportDefinitionDto>>> ListReportsAsync(CancellationToken ct) =>
        Task.FromResult(Make<IReadOnlyList<ReportDefinitionDto>>([new ReportDefinitionDto("asset-register", "Asset register", "All assets", ["bank"])]));

    public Task<ApiResult<ReportTableDto>> RunReportAsync(string reportId, string? bank, CancellationToken ct)
    {
        Ran.Add(reportId);
        Banks.Add(bank);
        var rows = new List<IReadOnlyDictionary<string, string>> { new Dictionary<string, string> { ["A"] = "1", ["B"] = "2" } };
        return Task.FromResult(Make(new ReportTableDto(reportId, "Asset register", DateTimeOffset.UtcNow, false, ["note"], ["A", "B"], rows)));
    }

    public Task<ApiResult<ItemsPageDto<ReportRunDto>>> ListReportRunsAsync(CancellationToken ct) =>
        Task.FromResult(Make(new ItemsPageDto<ReportRunDto>([], null)));
}

public sealed class FakeFleetBoth : IDashboardApi, IFleetManagementApi
{
    private readonly FakeApi api = new();
    private readonly FakeFleet fleet = new();

        public Task<ApiResult<FleetSummaryDto>> GetFleetSummaryAsync(CancellationToken ct) => api.GetFleetSummaryAsync(ct);
        public Task<ApiResult<IReadOnlyList<CashAttentionDto>>> GetCashAttentionAsync(CancellationToken ct) => api.GetCashAttentionAsync(ct);
        public Task<ApiResult<PagedResult<AtmSummaryDto>>> ListAtmsAsync(AtmQuery query, CancellationToken ct) => api.ListAtmsAsync(query, ct);
        public Task<ApiResult<AtmDetailDto>> GetAtmAsync(string terminalId, CancellationToken ct) => api.GetAtmAsync(terminalId, ct);
        public Task<ApiResult<CursorPage<EventDto>>> GetEventsAsync(string terminalId, EventQuery query, CancellationToken ct) => api.GetEventsAsync(terminalId, query, ct);
        public Task<ApiResult<IReadOnlyList<HealthPointDto>>> GetHealthHistoryAsync(string terminalId, DateTimeOffset? from, CancellationToken ct) => api.GetHealthHistoryAsync(terminalId, from, ct);
        public Task<ApiResult<PagedResult<AlertDto>>> ListAlertsAsync(AlertQuery query, CancellationToken ct) => api.ListAlertsAsync(query, ct);
        public Task<ApiResult<AlertDetailDto>> GetAlertAsync(Guid alertId, CancellationToken ct) => api.GetAlertAsync(alertId, ct);
        public Task<ApiResult<AlertDto>> ExecuteAlertCommandAsync(Guid alertId, AlertCommand command, string? etag, string? text, DateTimeOffset? until, CancellationToken ct) => api.ExecuteAlertCommandAsync(alertId, command, etag, text, until, ct);

    public Task<ApiResult<FleetHealthDto>> GetFleetHealthAsync(string? bank, CancellationToken ct) => fleet.GetFleetHealthAsync(bank, ct);
    public Task<ApiResult<ComplianceReportDto>> GetComplianceReportAsync(string? bank, CancellationToken ct) => fleet.GetComplianceReportAsync(bank, ct);
    public Task<ApiResult<RefreshForecastDto>> GetRefreshForecastAsync(string? bank, CancellationToken ct) => fleet.GetRefreshForecastAsync(bank, ct);
    public Task<ApiResult<IReadOnlyList<ReportDefinitionDto>>> ListReportsAsync(CancellationToken ct) => fleet.ListReportsAsync(ct);
    public Task<ApiResult<ReportTableDto>> RunReportAsync(string reportId, string? bank, CancellationToken ct) => fleet.RunReportAsync(reportId, bank, ct);
    public Task<ApiResult<ItemsPageDto<ReportRunDto>>> ListReportRunsAsync(CancellationToken ct) => fleet.ListReportRunsAsync(ct);
}

public sealed class FleetPageTests
{
    private static string Jwt(string role) => "h." + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($$"""{"preferred_username":"olivia","roles":["{{role}}"]}""")).TrimEnd('=') + ".s";

    [Fact]
    public async Task Health_page_shows_availability_and_passes_the_bank_filter_upper_cased()
    {
        var fleet = new FakeFleet();
        var vm = new FleetHealthViewModel(fleet) { Bank = " b1 " };
        await vm.LoadAsync(default);
        Assert.Equal("87.5 %", vm.AvailabilityText);
        Assert.Equal("B1", fleet.Banks.Single());
        Assert.Contains("10 operational assets", vm.CoverageText);
    }

    [Fact]
    public async Task A_page_that_is_switched_off_says_so()
    {
        var vm = new FleetHealthViewModel(new FakeFleet { Outcome = ApiOutcome.NotFound });
        await vm.LoadAsync(default);
        Assert.Contains("not switched on", vm.ErrorMessage);
        Assert.Null(vm.Report);
    }

    [Fact]
    public async Task Compliance_page_does_not_count_unassessed_controls_as_passed()
    {
        var vm = new FleetComplianceViewModel(new FakeFleet());
        await vm.LoadAsync(default);
        Assert.Equal(1, vm.NotAssessed);
        Assert.Contains("not counted as passed", vm.NotAssessedText);
        Assert.Single(vm.Findings);
    }

    [Fact]
    public async Task Capacity_page_sums_only_positive_gaps()
    {
        var vm = new FleetCapacityViewModel(new FakeFleet());
        await vm.LoadAsync(default);
        Assert.Equal(3, vm.UnplannedUnits);
    }

    [Fact]
    public async Task Reports_page_runs_the_selected_report_and_shows_cells_in_column_order()
    {
        var fleet = new FakeFleet();
        var vm = new FleetReportsViewModel(fleet);
        await vm.LoadAsync(default);
        Assert.Equal("asset-register", vm.Selected?.Id);
        await vm.RunSelectedCommand.ExecuteAsync(null);
        Assert.Equal(["asset-register"], fleet.Ran);
        Assert.Equal(new[] { "1", "2" }, vm.TableRows.Single());
    }

    [Fact]
    public async Task Reports_page_without_a_selection_does_not_call_the_server()
    {
        var fleet = new FakeFleet();
        var vm = new FleetReportsViewModel(fleet);
        await vm.RunSelectedCommand.ExecuteAsync(null);
        Assert.Empty(fleet.Ran);
        Assert.NotNull(vm.ErrorMessage);
    }

    [Fact]
    public async Task Shell_adds_the_fleet_pages_only_when_the_api_supports_them_and_respects_rank()
    {
        var plain = new ShellViewModel(new FakeApi(), new FakeLive(), new StaticTokenProvider(Jwt("Viewer")), new InlineDispatcher(), new DashboardOptions { RefreshSeconds = 3600 }, TimeProvider.System);
        await plain.StartAsync(default);
        Assert.DoesNotContain(plain.VisiblePages, p => p is FleetPageViewModel);
        await plain.DisposeAsync();

        var viewer = new ShellViewModel(new FakeFleetBoth(), new FakeLive(), new StaticTokenProvider(Jwt("Viewer")), new InlineDispatcher(), new DashboardOptions { RefreshSeconds = 3600 }, TimeProvider.System);
        await viewer.StartAsync(default);
        Assert.Contains(viewer.VisiblePages, p => p is FleetHealthViewModel);
        Assert.DoesNotContain(viewer.VisiblePages, p => p is FleetReportsViewModel);
        await viewer.DisposeAsync();

        var supervisor = new ShellViewModel(new FakeFleetBoth(), new FakeLive(), new StaticTokenProvider(Jwt("Supervisor")), new InlineDispatcher(), new DashboardOptions { RefreshSeconds = 3600 }, TimeProvider.System);
        await supervisor.StartAsync(default);
        Assert.Contains(supervisor.VisiblePages, p => p is FleetReportsViewModel);
        await supervisor.DisposeAsync();
    }
}
