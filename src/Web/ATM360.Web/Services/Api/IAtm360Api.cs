using Atm360.Api.Contracts;

namespace Atm360.Web.Services.Api;

public sealed record AtmQuery(string? Region = null, string? Vendor = null, string? Operational = null, string? Connectivity = null, string? Health = null, string? Search = null, int Page = 1, int PageSize = 50, string? Sort = null, string? Dir = null, bool IncludeActivity = false);

public sealed record DeviceQuery(string? Terminal = null, string? Vendor = null, string? Region = null, string? DeviceClass = null, string? State = null, string? Alarm = null, string? Search = null, string? Sort = null, string? Dir = null, int Page = 1, int PageSize = 50);

public sealed record FleetEventQuery(string? Terminal = null, string? Vendor = null, string? Region = null, string? Device = null, string? Type = null, string? MinSeverity = null, string? Origin = null, DateTimeOffset? From = null, DateTimeOffset? To = null, int Limit = 200, string? Cursor = null);

public sealed record QuarantineQuery(string? Reason = null, string? Terminal = null, DateTimeOffset? From = null, DateTimeOffset? To = null, int Page = 1, int PageSize = 50);

public sealed record AlertQuery(string State = "Live", string? MinSeverity = null, string? TerminalId = null, string? Region = null, int Page = 1, int PageSize = 50);

/// <summary>The portal's only door to operational data: the existing ATM360 REST API. Nothing here talks to SQL Server.</summary>
public interface IAtm360Api
{
    Task<ApiResult<FleetSummaryDto>> GetFleetSummaryAsync(CancellationToken ct);

    Task<ApiResult<PagedResult<AtmSummaryDto>>> ListAtmsAsync(AtmQuery q, CancellationToken ct);

    Task<ApiResult<PagedResult<DeviceRowDto>>> ListDevicesAsync(DeviceQuery q, CancellationToken ct);

    Task<ApiResult<CursorPage<EventDto>>> ListFleetEventsAsync(FleetEventQuery q, CancellationToken ct);

    /// <summary>Supervisor and above. A 503 means the API's database login cannot read the quarantine table yet.</summary>
    Task<ApiResult<QuarantinePageDto>> ListQuarantineAsync(QuarantineQuery q, CancellationToken ct);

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

    /// <summary>assignee "@me" assigns to the signed-in user as the API knows them; null clears the assignment (G-05).</summary>
    Task<ApiResult<AlertDto>> AssignAlertAsync(Guid id, string? assignee, string? etag, CancellationToken ct);

    Task<ApiResult<IReadOnlyList<AlertCommentDto>>> ListAlertCommentsAsync(Guid id, CancellationToken ct);

    /// <summary>kind is Comment (default) or ResolutionNote.</summary>
    Task<ApiResult<AlertCommentDto>> AddAlertCommentAsync(Guid id, string body, string? kind, CancellationToken ct);

    /// <summary>With from and to the window is [from, to) in UTC and days is ignored by the server. Without them it is the trailing days ending now.</summary>
    Task<ApiResult<ReliabilityDto>> GetReliabilityAsync(int days, string groupBy, string? region, CancellationToken ct, DateTimeOffset? from = null, DateTimeOffset? to = null, string? vendor = null);

    Task<ApiResult<FleetTrendDto>> GetFleetTrendsAsync(DateTimeOffset? from, DateTimeOffset? to, string bucket, string? region, string? vendor, CancellationToken ct);

    Task<ApiResult<FaultTrendDto>> GetFaultTrendAsync(DateTimeOffset? from, DateTimeOffset? to, string bucket, string? region, string? vendor, CancellationToken ct);

    Task<ApiResult<RecurringFaultsDto>> GetRecurringFaultsAsync(int days, int min, string? region, int limit, CancellationToken ct);

    Task<ApiResult<AtmForecastDto>> GetForecastAsync(string terminalId, CancellationToken ct);

    Task<ApiResult<CashOutlookDto>> GetCashOutlookAsync(int hours, string? region, int limit, CancellationToken ct);

    Task<ApiResult<PresenceDto>> GetPresenceAsync(CancellationToken ct);

    /// <summary>The allow-listed remote operations, with risk class, approvals needed and whether this site has switched each on. A 404 means remote operations are off on the server.</summary>
    Task<ApiResult<IReadOnlyList<CommandTypeDto>>> GetCommandCatalogueAsync(CancellationToken ct);

    /// <summary>File transfer history (file.pull and file.push). A 404 means file transfer is off on the server.</summary>
    Task<ApiResult<IReadOnlyList<TransferDto>>> GetTransfersAsync(string? terminalId, CancellationToken ct);

    Task<ApiResult<IReadOnlyList<LibraryFileDto>>> GetTransferLibraryAsync(CancellationToken ct);

    Task<ApiResult<LibraryFileDto>> UploadLibraryFileAsync(string name, Stream content, long length, CancellationToken ct);

    Task<ApiResult<ReceivedFile>> DownloadTransferAsync(Guid transferId, CancellationToken ct);

    Task<ApiResult<ReceivedFile>> DownloadEjAsync(EjDownloadRequest request, CancellationToken ct);

    /// <summary>Collected EJ sources: counts, last sequence, gaps and last received time. Metadata only. A 404 means EJ is off on the server.</summary>
    Task<ApiResult<IReadOnlyList<EjSourceDto>>> GetEjSourcesAsync(string? terminalId, CancellationToken ct);

    Task<ApiResult<IReadOnlyList<CommandDto>>> ListCommandsAsync(string? terminalId, string? state, int take, CancellationToken ct);

    /// <summary>The server applies the allow-list, the prohibited-capability guard, authorization, idempotency and limits. The portal adds no rules of its own.</summary>
    Task<ApiResult<CommandDto>> SubmitCommandAsync(SubmitCommandRequest request, CancellationToken ct);

    Task<ApiResult<CommandDto>> ApproveCommandAsync(Guid id, string? comment, CancellationToken ct);

    Task<ApiResult<CommandDto>> CancelCommandAsync(Guid id, string? reason, CancellationToken ct);

    /// <summary>GET /health/ready on the API host. Anonymous. Not-ready means the API cannot reach its database.</summary>
    Task<ApiResult<string>> GetReadinessAsync(CancellationToken ct);
}

/// <summary>A received file being streamed from the server. Dispose it to release the connection.</summary>
public sealed class ReceivedFile(string fileName, Stream content, string? sha256, IDisposable owner) : IDisposable
{
    public string FileName { get; } = fileName;

    public Stream Content { get; } = content;

    public string? Sha256 { get; } = sha256;

    public void Dispose() { Content.Dispose(); owner.Dispose(); }
}
