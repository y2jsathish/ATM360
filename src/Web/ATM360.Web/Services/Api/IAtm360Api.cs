using Atm360.Api.Contracts;

namespace Atm360.Web.Services.Api;

public sealed record AtmQuery(string? Region = null, string? Vendor = null, string? Operational = null, string? Connectivity = null, string? Health = null, string? Search = null, int Page = 1, int PageSize = 50);

public sealed record AlertQuery(string State = "Live", string? MinSeverity = null, string? TerminalId = null, string? Region = null, int Page = 1, int PageSize = 50);

/// <summary>The portal's only door to operational data: the existing ATM360 REST API. Nothing here talks to SQL Server.</summary>
public interface IAtm360Api
{
    Task<ApiResult<FleetSummaryDto>> GetFleetSummaryAsync(CancellationToken ct);

    Task<ApiResult<PagedResult<AtmSummaryDto>>> ListAtmsAsync(AtmQuery q, CancellationToken ct);

    Task<ApiResult<AtmDetailDto>> GetAtmAsync(string terminalId, CancellationToken ct);

    Task<ApiResult<CursorPage<EventDto>>> GetEventsAsync(string terminalId, DateTimeOffset? from, DateTimeOffset? to, string? minSeverity, string? type, int? limit, string? cursor, CancellationToken ct);

    Task<ApiResult<IReadOnlyList<HealthPointDto>>> GetHealthHistoryAsync(string terminalId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct);

    Task<ApiResult<IReadOnlyList<StatusChangeDto>>> GetStatusHistoryAsync(string terminalId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct);

    Task<ApiResult<IReadOnlyList<CashPointDto>>> GetCashHistoryAsync(string terminalId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct);

    Task<ApiResult<IReadOnlyList<CashAcceptorUnitView>>> GetCashAcceptorUnitsAsync(string terminalId, CancellationToken ct);

    Task<ApiResult<IReadOnlyList<CashAttentionDto>>> GetCashAttentionAsync(CancellationToken ct);

    Task<ApiResult<PagedResult<AlertDto>>> ListAlertsAsync(AlertQuery q, CancellationToken ct);

    Task<ApiResult<AlertDetailDto>> GetAlertAsync(Guid id, CancellationToken ct);

    /// <summary>action is one of acknowledge, resolve, reopen, unsuppress. Suppress has its own call because it needs a window.</summary>
    Task<ApiResult<AlertDto>> ChangeAlertAsync(Guid id, string action, string? etag, string? note, CancellationToken ct);

    Task<ApiResult<ReliabilityDto>> GetReliabilityAsync(int days, string groupBy, string? region, CancellationToken ct);

    Task<ApiResult<RecurringFaultsDto>> GetRecurringFaultsAsync(int days, int min, string? region, int limit, CancellationToken ct);

    Task<ApiResult<AtmForecastDto>> GetForecastAsync(string terminalId, CancellationToken ct);

    Task<ApiResult<CashOutlookDto>> GetCashOutlookAsync(int hours, string? region, int limit, CancellationToken ct);

    Task<ApiResult<PresenceDto>> GetPresenceAsync(CancellationToken ct);

    /// <summary>GET /health/ready on the API host. Anonymous. Not-ready means the API cannot reach its database.</summary>
    Task<ApiResult<string>> GetReadinessAsync(CancellationToken ct);
}
