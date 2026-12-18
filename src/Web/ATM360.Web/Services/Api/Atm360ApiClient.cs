using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Atm360.Api.Contracts;
using Atm360.Web.Services.Auth;

namespace Atm360.Web.Services.Api;

public sealed class Atm360ApiClient(HttpClient http, TokenStore tokens, TimeProvider time) : IAtm360Api
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<ApiResult<FleetSummaryDto>> GetFleetSummaryAsync(CancellationToken ct) => Get<FleetSummaryDto>("api/v1/fleet/summary", ct);

    public Task<ApiResult<PagedResult<AtmSummaryDto>>> ListAtmsAsync(AtmQuery q, CancellationToken ct) =>
        Get<PagedResult<AtmSummaryDto>>(Url("api/v1/atms", ("region", q.Region), ("vendor", q.Vendor), ("operational", q.Operational), ("connectivity", q.Connectivity),
            ("health", q.Health), ("search", q.Search), ("page", q.Page), ("pageSize", q.PageSize), ("sort", q.Sort), ("dir", q.Dir), ("include", q.IncludeActivity ? "activity" : null)), ct);

    public Task<ApiResult<PagedResult<DeviceRowDto>>> ListDevicesAsync(DeviceQuery q, CancellationToken ct) =>
        Get<PagedResult<DeviceRowDto>>(Url("api/v1/devices", ("terminal", q.Terminal), ("vendor", q.Vendor), ("region", q.Region), ("deviceClass", q.DeviceClass), ("state", q.State), ("alarm", q.Alarm),
            ("search", q.Search), ("sort", q.Sort), ("dir", q.Dir), ("page", q.Page), ("pageSize", q.PageSize)), ct);

    public Task<ApiResult<CursorPage<EventDto>>> ListFleetEventsAsync(FleetEventQuery q, CancellationToken ct) =>
        Get<CursorPage<EventDto>>(Url("api/v1/events", ("terminal", q.Terminal), ("vendor", q.Vendor), ("region", q.Region), ("device", q.Device), ("type", q.Type), ("minSeverity", q.MinSeverity),
            ("origin", q.Origin), ("from", q.From), ("to", q.To), ("limit", q.Limit), ("cursor", q.Cursor)), ct);

    public Task<ApiResult<QuarantinePageDto>> ListQuarantineAsync(QuarantineQuery q, CancellationToken ct) =>
        Get<QuarantinePageDto>(Url("api/v1/ingest/quarantine", ("reason", q.Reason), ("terminal", q.Terminal), ("from", q.From), ("to", q.To), ("page", q.Page), ("pageSize", q.PageSize)), ct);

    public Task<ApiResult<AtmDetailDto>> GetAtmAsync(string terminalId, CancellationToken ct) => Get<AtmDetailDto>($"api/v1/atms/{Uri.EscapeDataString(terminalId)}", ct);

    public Task<ApiResult<CursorPage<EventDto>>> GetEventsAsync(string terminalId, DateTimeOffset? from, DateTimeOffset? to, string? minSeverity, string? type, int? limit, string? cursor, CancellationToken ct) =>
        Get<CursorPage<EventDto>>(Url($"api/v1/atms/{Uri.EscapeDataString(terminalId)}/events", ("from", from), ("to", to), ("minSeverity", minSeverity), ("type", type), ("limit", limit), ("cursor", cursor)), ct);

    public Task<ApiResult<IReadOnlyList<HealthPointDto>>> GetHealthHistoryAsync(string terminalId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) =>
        Get<IReadOnlyList<HealthPointDto>>(Url($"api/v1/atms/{Uri.EscapeDataString(terminalId)}/health-history", ("from", from), ("to", to)), ct);

    public Task<ApiResult<IReadOnlyList<StatusChangeDto>>> GetStatusHistoryAsync(string terminalId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) =>
        Get<IReadOnlyList<StatusChangeDto>>(Url($"api/v1/atms/{Uri.EscapeDataString(terminalId)}/status-history", ("from", from), ("to", to)), ct);

    public Task<ApiResult<IReadOnlyList<CashPointDto>>> GetCashHistoryAsync(string terminalId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct) =>
        Get<IReadOnlyList<CashPointDto>>(Url($"api/v1/atms/{Uri.EscapeDataString(terminalId)}/cash-history", ("from", from), ("to", to)), ct);

    public Task<ApiResult<IReadOnlyList<CashAcceptorUnitView>>> GetCashAcceptorUnitsAsync(string terminalId, CancellationToken ct) =>
        Get<IReadOnlyList<CashAcceptorUnitView>>($"api/v1/atms/{Uri.EscapeDataString(terminalId)}/cash-units", ct);

    public Task<ApiResult<IReadOnlyList<CashAttentionDto>>> GetCashAttentionAsync(CancellationToken ct) => Get<IReadOnlyList<CashAttentionDto>>("api/v1/fleet/cash-attention", ct);

    public Task<ApiResult<PagedResult<AlertDto>>> ListAlertsAsync(AlertQuery q, CancellationToken ct) =>
        Get<PagedResult<AlertDto>>(Url("api/v1/alerts", ("state", q.State), ("minSeverity", q.MinSeverity), ("terminalId", q.TerminalId), ("region", q.Region), ("page", q.Page), ("pageSize", q.PageSize)), ct);

    public Task<ApiResult<AlertDetailDto>> GetAlertAsync(Guid id, CancellationToken ct) => Get<AlertDetailDto>($"api/v1/alerts/{id}", ct);

    public async Task<ApiResult<AlertDto>> AssignAlertAsync(Guid id, string? assignee, string? etag, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, $"api/v1/alerts/{id}/assignee") { Content = JsonContent.Create(new AssignRequest(assignee), options: Json) };
        if (!string.IsNullOrEmpty(etag))
        {
            req.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        return await Send<AlertDto>(req, ct);
    }

    public async Task<ApiResult<IReadOnlyList<AlertCommentDto>>> ListAlertCommentsAsync(Guid id, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"api/v1/alerts/{id}/comments");
        var r = await Send<List<AlertCommentDto>>(req, ct);
        return r.Ok ? ApiResult<IReadOnlyList<AlertCommentDto>>.Success(r.Value!, r.RetrievedUtc) : ApiResult<IReadOnlyList<AlertCommentDto>>.Fail(r.Failure, r.Detail, r.RetrievedUtc);
    }

    public async Task<ApiResult<AlertCommentDto>> AddAlertCommentAsync(Guid id, string body, string? kind, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"api/v1/alerts/{id}/comments") { Content = JsonContent.Create(new AddCommentRequest(body, kind), options: Json) };
        return await Send<AlertCommentDto>(req, ct);
    }

    public async Task<ApiResult<AlertDto>> ChangeAlertAsync(Guid id, string action, string? etag, string? note, CancellationToken ct)
    {
        if (action is not ("acknowledge" or "resolve" or "reopen" or "unsuppress"))
        {
            return ApiResult<AlertDto>.Fail(ApiFailure.BadRequest, "Unsupported alert action.", time.GetUtcNow());
        }

        object? body = action switch
        {
            "acknowledge" => new AcknowledgeRequest(note),
            "resolve" => new ResolveRequest(note ?? string.Empty),
            "reopen" => new ReopenRequest(note),
            _ => null,
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"api/v1/alerts/{id}/{action}") { Content = body is null ? null : JsonContent.Create(body, options: Json) };
        if (!string.IsNullOrEmpty(etag))
        {
            req.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        return await Send<AlertDto>(req, ct);
    }

    public Task<ApiResult<ReliabilityDto>> GetReliabilityAsync(int days, string groupBy, string? region, CancellationToken ct, DateTimeOffset? from = null, DateTimeOffset? to = null, string? vendor = null) =>
        Get<ReliabilityDto>(Url("api/v1/analytics/reliability", ("days", days), ("groupBy", groupBy), ("region", region), ("from", from), ("to", to), ("vendor", vendor)), ct);

    public Task<ApiResult<FleetTrendDto>> GetFleetTrendsAsync(DateTimeOffset? from, DateTimeOffset? to, string bucket, string? region, string? vendor, CancellationToken ct) =>
        Get<FleetTrendDto>(Url("api/v1/fleet/trends", ("from", from), ("to", to), ("bucket", bucket), ("region", region), ("vendor", vendor)), ct);

    public Task<ApiResult<FaultTrendDto>> GetFaultTrendAsync(DateTimeOffset? from, DateTimeOffset? to, string bucket, string? region, string? vendor, CancellationToken ct) =>
        Get<FaultTrendDto>(Url("api/v1/analytics/fault-trend", ("from", from), ("to", to), ("bucket", bucket), ("region", region), ("vendor", vendor)), ct);

    public Task<ApiResult<RecurringFaultsDto>> GetRecurringFaultsAsync(int days, int min, string? region, int limit, CancellationToken ct) =>
        Get<RecurringFaultsDto>(Url("api/v1/analytics/recurring-faults", ("days", days), ("min", min), ("region", region), ("limit", limit)), ct);

    public Task<ApiResult<AtmForecastDto>> GetForecastAsync(string terminalId, CancellationToken ct) => Get<AtmForecastDto>($"api/v1/atms/{Uri.EscapeDataString(terminalId)}/forecast", ct);

    public Task<ApiResult<CashOutlookDto>> GetCashOutlookAsync(int hours, string? region, int limit, CancellationToken ct) =>
        Get<CashOutlookDto>(Url("api/v1/analytics/cash-outlook", ("hours", hours), ("region", region), ("limit", limit)), ct);

    public Task<ApiResult<PresenceDto>> GetPresenceAsync(CancellationToken ct) => Get<PresenceDto>("api/v1/live/presence", ct);

    public Task<ApiResult<IReadOnlyList<TransferDto>>> GetTransfersAsync(string? terminalId, CancellationToken ct) =>
        Get<IReadOnlyList<TransferDto>>(string.IsNullOrWhiteSpace(terminalId) ? "api/v1/operations/transfers" : $"api/v1/operations/transfers?terminalId={Uri.EscapeDataString(terminalId.Trim())}", ct);

    public Task<ApiResult<IReadOnlyList<LibraryFileDto>>> GetTransferLibraryAsync(CancellationToken ct) => Get<IReadOnlyList<LibraryFileDto>>("api/v1/operations/transfer-library", ct);

    public async Task<ApiResult<LibraryFileDto>> UploadLibraryFileAsync(string name, Stream content, long length, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, "api/v1/operations/transfer-library/" + Uri.EscapeDataString(name));
        var body = new StreamContent(content);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        body.Headers.ContentLength = length;
        req.Content = body;
        return await Send<LibraryFileDto>(req, ct);
    }

    public Task<ApiResult<ReceivedFile>> DownloadTransferAsync(Guid transferId, CancellationToken ct) =>
        SendForFile(new HttpRequestMessage(HttpMethod.Get, $"api/v1/operations/transfers/{transferId}/download"), transferId.ToString("N"), ct);

    public Task<ApiResult<ReceivedFile>> DownloadEjAsync(EjDownloadRequest request, CancellationToken ct) =>
        SendForFile(new HttpRequestMessage(HttpMethod.Post, "api/v1/ej/download") { Content = JsonContent.Create(request, options: Json) }, "journal.txt", ct);

    /// <summary>Sends the request and hands back the response body as a stream, without reading it into memory. Dispose the result to release the connection.</summary>
    private async Task<ApiResult<ReceivedFile>> SendForFile(HttpRequestMessage req, string fallbackName, CancellationToken ct)
    {
        try
        {
            if (tokens.HasToken) { req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken); }
            else if (tokens.Expired) { req.Dispose(); return ApiResult<ReceivedFile>.Fail(ApiFailure.Unauthorized, "Session token expired.", time.GetUtcNow()); }
            var r = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!r.IsSuccessStatusCode)
            {
                string? detail = null;
                try
                {
                    var p = await r.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
                    detail = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("detail", out var d) ? d.GetString() : null;
                }
                catch (Exception e) when (e is JsonException or NotSupportedException) { /* the status code is enough */ }

                var failure = ApiResult<ReceivedFile>.Fail(ApiResult<ReceivedFile>.Classify(r.StatusCode), detail, time.GetUtcNow());
                r.Dispose(); req.Dispose();
                return failure;
            }

            var name = r.Content.Headers.ContentDisposition?.FileNameStar ?? r.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? fallbackName;
            var sha = r.Headers.TryGetValues("X-File-Sha256", out var v) ? v.FirstOrDefault() : null;
            var stream = await r.Content.ReadAsStreamAsync(ct);
            return ApiResult<ReceivedFile>.Success(new ReceivedFile(name, stream, sha, new Both(r, req)), time.GetUtcNow());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { req.Dispose(); return ApiResult<ReceivedFile>.Fail(ApiFailure.Cancelled, null, time.GetUtcNow()); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { req.Dispose(); return ApiResult<ReceivedFile>.Fail(ApiFailure.Unavailable, e.GetType().Name, time.GetUtcNow()); }
    }

    private sealed class Both(IDisposable a, IDisposable b) : IDisposable { public void Dispose() { a.Dispose(); b.Dispose(); } }

    public Task<ApiResult<IReadOnlyList<EjSourceDto>>> GetEjSourcesAsync(string? terminalId, CancellationToken ct) =>
        Get<IReadOnlyList<EjSourceDto>>(string.IsNullOrWhiteSpace(terminalId) ? "api/v1/ej/sources" : $"api/v1/ej/sources?terminalId={Uri.EscapeDataString(terminalId.Trim())}", ct);

    public Task<ApiResult<IReadOnlyList<CommandTypeDto>>> GetCommandCatalogueAsync(CancellationToken ct) => Get<IReadOnlyList<CommandTypeDto>>("api/v1/operations/catalogue", ct);

    public Task<ApiResult<IReadOnlyList<CommandDto>>> ListCommandsAsync(string? terminalId, string? state, int take, CancellationToken ct) =>
        Get<IReadOnlyList<CommandDto>>(Url("api/v1/operations/commands", ("terminalId", terminalId), ("state", state), ("take", take)), ct);

    public async Task<ApiResult<CommandDto>> SubmitCommandAsync(SubmitCommandRequest request, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "api/v1/operations/commands") { Content = JsonContent.Create(request, options: Json) };
        return await Send<CommandDto>(req, ct);
    }

    public async Task<ApiResult<CommandDto>> ApproveCommandAsync(Guid id, string? comment, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"api/v1/operations/commands/{id}/approve") { Content = JsonContent.Create(new ApproveRequest(comment), options: Json) };
        return await Send<CommandDto>(req, ct);
    }

    public async Task<ApiResult<CommandDto>> CancelCommandAsync(Guid id, string? reason, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"api/v1/operations/commands/{id}/cancel") { Content = JsonContent.Create(new CancelRequest(reason), options: Json) };
        return await Send<CommandDto>(req, ct);
    }

    public async Task<ApiResult<string>> GetReadinessAsync(CancellationToken ct)
    {
        try
        {
            using var ready = new HttpRequestMessage(HttpMethod.Get, "health/ready");
            using var r = await http.SendAsync(ready, ct);
            var body = await r.Content.ReadAsStringAsync(ct);
            return r.IsSuccessStatusCode
                ? ApiResult<string>.Success(body, time.GetUtcNow())
                : ApiResult<string>.Fail(ApiFailure.Unavailable, $"HTTP {(int)r.StatusCode}: {body}", time.GetUtcNow());
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return ApiResult<string>.Fail(ct.IsCancellationRequested ? ApiFailure.Cancelled : ApiFailure.Unavailable, e.Message, time.GetUtcNow());
        }
    }

    internal static string Url(string path, params (string Key, object? Value)[] query)
    {
        var parts = new List<string>();
        foreach (var (k, v) in query)
        {
            var s = v switch
            {
                null => null,
                string str => string.IsNullOrWhiteSpace(str) ? null : str,
                DateTimeOffset d => d.UtcDateTime.ToString("o", CultureInfo.InvariantCulture),
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => v.ToString(),
            };
            if (s is not null)
            {
                parts.Add($"{Uri.EscapeDataString(k)}={Uri.EscapeDataString(s)}");
            }
        }

        return parts.Count == 0 ? path : $"{path}?{string.Join('&', parts)}";
    }

    private async Task<ApiResult<T>> Get<T>(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        return await Send<T>(req, ct);
    }

    private async Task<ApiResult<T>> Send<T>(HttpRequestMessage req, CancellationToken ct)
    {
        try
        {
            if (tokens.HasToken)
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
            }
            else if (tokens.Expired)
            {
                return ApiResult<T>.Fail(ApiFailure.Unauthorized, "Session token expired.", time.GetUtcNow());
            }

            using var r = await http.SendAsync(req, ct);
            if (r.IsSuccessStatusCode)
            {
                var v = await r.Content.ReadFromJsonAsync<T>(Json, ct);
                return v is null ? ApiResult<T>.Fail(ApiFailure.Unavailable, "Empty response.", time.GetUtcNow()) : ApiResult<T>.Success(v, time.GetUtcNow());
            }

            string? detail = null;
            try
            {
                var p = await r.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
                detail = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("detail", out var d) ? d.GetString() : null;
            }
            catch (Exception e) when (e is JsonException or NotSupportedException)
            {
                // not a problem document; the status code is enough
            }

            return ApiResult<T>.Fail(ApiResult<T>.Classify(r.StatusCode), detail, time.GetUtcNow());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ApiResult<T>.Fail(ApiFailure.Cancelled, null, time.GetUtcNow());
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            // Timeout, connection refused, TLS failure, or a malformed body. Never log the URL query or token.
            return ApiResult<T>.Fail(ApiFailure.Unavailable, e.GetType().Name, time.GetUtcNow());
        }
    }
}
