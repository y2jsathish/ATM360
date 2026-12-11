namespace Atm360.Dashboard.Core.Api;

// Shapes of the fleet management answers (Phase 18). They mirror the REST API, which applies the viewer's bank, region and vendor scope; the dashboard never filters for security.

public sealed record HealthCountsDto(int Assets, int InService, int Degraded, int OutOfService, int Disconnected, int Silent, int Maintenance, int Unknown, int NoStatus, int Unlinked, double? Availability);

public sealed record HealthGroupDto(string Key, HealthCountsDto Counts);

public sealed record OutageDto(Guid AssetId, string TerminalId, string BankCode, string RegionCode, string State, DateTimeOffset SinceUtc, double Hours);

public sealed record FleetHealthDto(DateTimeOffset AtUtc, bool Truncated, HealthCountsDto Total, IReadOnlyList<HealthGroupDto> ByBank, IReadOnlyList<HealthGroupDto> ByRegion, IReadOnlyList<HealthGroupDto> ByVendor, IReadOnlyList<OutageDto> LongestOutages);

public sealed record ComplianceControlDto(string Id, string Title, string Severity, bool Assessed, int Passed, int Failed, int Waived);

public sealed record ComplianceFindingDto(Guid AssetId, string ControlId, string Severity, string Detail);

public sealed record ComplianceReportDto(DateTimeOffset AtUtc, int AssetsChecked, bool Truncated, double? Score, IReadOnlyList<ComplianceControlDto> Controls, IReadOnlyDictionary<string, double?> ScoreByBank, IReadOnlyList<ComplianceFindingDto> Findings);

public sealed record RefreshRowDto(string Period, string BankCode, int Due, int DueByAge, int DueByEndOfSupport, int Planned, int Gap);

public sealed record RefreshForecastDto(DateTimeOffset AtUtc, int RefreshAgeYears, int LiveAssets, int Overdue, IReadOnlyList<RefreshRowDto> Rows);

public sealed record ReportDefinitionDto(string Id, string Title, string Description, IReadOnlyList<string> Filters);

public sealed record ReportTableDto(string ReportId, string Title, DateTimeOffset GeneratedUtc, bool Truncated, IReadOnlyList<string> Notes, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyDictionary<string, string>> Rows);

public sealed record ReportRunDto(Guid Id, Guid? ScheduleId, string ReportId, string? Bank, string Format, DateTimeOffset AtUtc, string RequestedBy, int Rows, int Chars, bool Truncated, string Status, string? Error, bool HasContent);

public sealed record ItemsPageDto<T>(IReadOnlyList<T> Items, long? NextAfter);

/// <summary>The fleet management reads (Phase 18K, 18J, 18L, 18O). Separate from <see cref="IDashboardApi"/> so a server or test double without fleet management still works.</summary>
public interface IFleetManagementApi
{
    Task<ApiResult<FleetHealthDto>> GetFleetHealthAsync(string? bank, CancellationToken ct);

    Task<ApiResult<ComplianceReportDto>> GetComplianceReportAsync(string? bank, CancellationToken ct);

    Task<ApiResult<RefreshForecastDto>> GetRefreshForecastAsync(string? bank, CancellationToken ct);

    Task<ApiResult<IReadOnlyList<ReportDefinitionDto>>> ListReportsAsync(CancellationToken ct);

    /// <summary>Runs a report and returns it as a table to show. Saving a report to a file is done through the API.</summary>
    Task<ApiResult<ReportTableDto>> RunReportAsync(string reportId, string? bank, CancellationToken ct);

    Task<ApiResult<ItemsPageDto<ReportRunDto>>> ListReportRunsAsync(CancellationToken ct);
}

public sealed partial class DashboardApiClient
{
    public Task<ApiResult<FleetHealthDto>> GetFleetHealthAsync(string? bank, CancellationToken ct) =>
        Get<FleetHealthDto>("api/v1/fleet/health" + Qs(("bank", bank)), ct);

    public Task<ApiResult<ComplianceReportDto>> GetComplianceReportAsync(string? bank, CancellationToken ct) =>
        Get<ComplianceReportDto>("api/v1/fleet/compliance/report" + Qs(("bank", bank)), ct);

    public Task<ApiResult<RefreshForecastDto>> GetRefreshForecastAsync(string? bank, CancellationToken ct) =>
        Get<RefreshForecastDto>("api/v1/fleet/capacity/refresh" + Qs(("bank", bank)), ct);

    public async Task<ApiResult<IReadOnlyList<ReportDefinitionDto>>> ListReportsAsync(CancellationToken ct) =>
        Map(await Get<List<ReportDefinitionDto>>("api/v1/fleet/reports", ct), v => (IReadOnlyList<ReportDefinitionDto>)v);

    public Task<ApiResult<ReportTableDto>> RunReportAsync(string reportId, string? bank, CancellationToken ct) =>
        Send<ReportTableDto>(HttpMethod.Post, $"api/v1/fleet/reports/{Uri.EscapeDataString(reportId)}/run", ct, new { bank, format = "Json" });

    public Task<ApiResult<ItemsPageDto<ReportRunDto>>> ListReportRunsAsync(CancellationToken ct) =>
        Get<ItemsPageDto<ReportRunDto>>("api/v1/fleet/reports/runs?pageSize=50", ct);
}
