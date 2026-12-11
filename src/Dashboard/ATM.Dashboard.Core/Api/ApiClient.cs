using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Atm360.Api.Contracts;
using Atm360.Dashboard.Core.Auth;

namespace Atm360.Dashboard.Core.Api;

public enum ApiOutcome
{
    Ok,
    Unauthorized,
    Forbidden,
    NotFound,
    Invalid,
    Conflict,
    PreconditionFailed,
    RateLimited,
    Unavailable,
}

/// <summary>Every call returns one of these; nothing throws for an expected failure, so a view model can always show a message.</summary>
public sealed record ApiResult<T>(ApiOutcome Outcome, T? Value = default, string? Message = null, string? ETag = null)
{
    public bool IsOk => Outcome == ApiOutcome.Ok;

    public static ApiResult<T> Ok(T value, string? etag = null) => new(ApiOutcome.Ok, value, null, etag);

    public string DisplayMessage => Message ?? Outcome switch
    {
        ApiOutcome.Unauthorized => "You are not signed in, or your sign-in has expired.",
        ApiOutcome.Forbidden => "Your role does not allow this.",
        ApiOutcome.NotFound => "That item was not found, or it is outside your scope.",
        ApiOutcome.RateLimited => "Too many requests. Try again in a minute.",
        ApiOutcome.Unavailable => "The ATM360 server cannot be reached.",
        _ => "The request failed.",
    };
}

public sealed record AtmQuery(string? Region = null, string? Vendor = null, string? Operational = null, string? Connectivity = null, string? Health = null, string? Search = null, int Page = 1, int PageSize = 50);

public sealed record AlertQuery(string? State = null, string? MinSeverity = null, string? TerminalId = null, string? Region = null, int Page = 1, int PageSize = 50);

public sealed record EventQuery(DateTimeOffset? From = null, DateTimeOffset? To = null, string? MinSeverity = null, string? Type = null, int Limit = 50, string? Cursor = null);

public enum AlertCommand
{
    Acknowledge,
    Resolve,
    Suppress,
    Unsuppress,
    Reopen,
}

public interface IDashboardApi
{
    Task<ApiResult<FleetSummaryDto>> GetFleetSummaryAsync(CancellationToken ct);

    Task<ApiResult<IReadOnlyList<CashAttentionDto>>> GetCashAttentionAsync(CancellationToken ct);

    Task<ApiResult<PagedResult<AtmSummaryDto>>> ListAtmsAsync(AtmQuery query, CancellationToken ct);

    Task<ApiResult<AtmDetailDto>> GetAtmAsync(string terminalId, CancellationToken ct);

    Task<ApiResult<CursorPage<EventDto>>> GetEventsAsync(string terminalId, EventQuery query, CancellationToken ct);

    Task<ApiResult<IReadOnlyList<HealthPointDto>>> GetHealthHistoryAsync(string terminalId, DateTimeOffset? from, CancellationToken ct);

    Task<ApiResult<PagedResult<AlertDto>>> ListAlertsAsync(AlertQuery query, CancellationToken ct);

    Task<ApiResult<AlertDetailDto>> GetAlertAsync(Guid alertId, CancellationToken ct);

    /// <summary>Runs an alert command. Pass the ETag the user last saw so a change made by someone else is refused instead of overwritten.</summary>
    Task<ApiResult<AlertDto>> ExecuteAlertCommandAsync(Guid alertId, AlertCommand command, string? etag, string? text, DateTimeOffset? until, CancellationToken ct);
}

public sealed partial class DashboardApiClient(HttpClient http, ITokenProvider tokens) : IDashboardApi, IOperationsApi
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<ApiResult<FleetSummaryDto>> GetFleetSummaryAsync(CancellationToken ct) => Get<FleetSummaryDto>("api/v1/fleet/summary", ct);

    public async Task<ApiResult<IReadOnlyList<CashAttentionDto>>> GetCashAttentionAsync(CancellationToken ct) =>
        Map(await Get<List<CashAttentionDto>>("api/v1/fleet/cash-attention", ct), v => (IReadOnlyList<CashAttentionDto>)v);

    public Task<ApiResult<PagedResult<AtmSummaryDto>>> ListAtmsAsync(AtmQuery q, CancellationToken ct) =>
        Get<PagedResult<AtmSummaryDto>>("api/v1/atms" + Qs(("region", q.Region), ("vendor", q.Vendor), ("operational", q.Operational), ("connectivity", q.Connectivity),
            ("health", q.Health), ("search", q.Search), ("page", q.Page.ToString()), ("pageSize", q.PageSize.ToString())), ct);

    public Task<ApiResult<AtmDetailDto>> GetAtmAsync(string terminalId, CancellationToken ct) => Get<AtmDetailDto>($"api/v1/atms/{Uri.EscapeDataString(terminalId)}", ct);

    public Task<ApiResult<CursorPage<EventDto>>> GetEventsAsync(string terminalId, EventQuery q, CancellationToken ct) =>
        Get<CursorPage<EventDto>>($"api/v1/atms/{Uri.EscapeDataString(terminalId)}/events" + Qs(("from", q.From?.ToString("o")), ("to", q.To?.ToString("o")),
            ("minSeverity", q.MinSeverity), ("type", q.Type), ("limit", q.Limit.ToString()), ("cursor", q.Cursor)), ct);

    public async Task<ApiResult<IReadOnlyList<HealthPointDto>>> GetHealthHistoryAsync(string terminalId, DateTimeOffset? from, CancellationToken ct) =>
        Map(await Get<List<HealthPointDto>>($"api/v1/atms/{Uri.EscapeDataString(terminalId)}/health-history" + Qs(("from", from?.ToString("o"))), ct), v => (IReadOnlyList<HealthPointDto>)v);

    public Task<ApiResult<PagedResult<AlertDto>>> ListAlertsAsync(AlertQuery q, CancellationToken ct) =>
        Get<PagedResult<AlertDto>>("api/v1/alerts" + Qs(("state", q.State), ("minSeverity", q.MinSeverity), ("terminalId", q.TerminalId), ("region", q.Region),
            ("page", q.Page.ToString()), ("pageSize", q.PageSize.ToString())), ct);

    public Task<ApiResult<AlertDetailDto>> GetAlertAsync(Guid alertId, CancellationToken ct) => Get<AlertDetailDto>($"api/v1/alerts/{alertId}", ct);

    public Task<ApiResult<AlertDto>> ExecuteAlertCommandAsync(Guid alertId, AlertCommand command, string? etag, string? text, DateTimeOffset? until, CancellationToken ct)
    {
        var (segment, body) = command switch
        {
            AlertCommand.Acknowledge => ("acknowledge", (object)new AcknowledgeRequest(text)),
            AlertCommand.Resolve => ("resolve", new ResolveRequest(text ?? string.Empty)),
            AlertCommand.Suppress => ("suppress", new SuppressRequest(until ?? DateTimeOffset.MinValue, text ?? string.Empty)),
            AlertCommand.Unsuppress => ("unsuppress", new object()),
            AlertCommand.Reopen => ("reopen", new ReopenRequest(text)),
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };
        return Send<AlertDto>(HttpMethod.Post, $"api/v1/alerts/{alertId}/{segment}", ct, body, etag);
    }

    private Task<ApiResult<T>> Get<T>(string url, CancellationToken ct) => Send<T>(HttpMethod.Get, url, ct);

    private async Task<ApiResult<T>> Send<T>(HttpMethod method, string url, CancellationToken ct, object? body = null, string? ifMatch = null)
    {
        try
        {
            using var req = new HttpRequestMessage(method, url);
            var token = await tokens.GetTokenAsync(ct);
            if (!string.IsNullOrEmpty(token))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            if (body is not null)
            {
                req.Content = JsonContent.Create(body, options: Json);
            }

            if (!string.IsNullOrEmpty(ifMatch))
            {
                req.Headers.TryAddWithoutValidation("If-Match", ifMatch.StartsWith('"') ? ifMatch : $"\"{ifMatch}\"");
            }

            using var res = await http.SendAsync(req, ct);
            if (res.IsSuccessStatusCode)
            {
                var value = await res.Content.ReadFromJsonAsync<T>(Json, ct);
                return value is null
                    ? new ApiResult<T>(ApiOutcome.Unavailable, Message: "The server sent an empty answer.")
                    : ApiResult<T>.Ok(value, res.Headers.ETag?.Tag.Trim('"'));
            }

            var outcome = res.StatusCode switch
            {
                HttpStatusCode.Unauthorized => ApiOutcome.Unauthorized,
                HttpStatusCode.Forbidden => ApiOutcome.Forbidden,
                HttpStatusCode.NotFound => ApiOutcome.NotFound,
                HttpStatusCode.BadRequest => ApiOutcome.Invalid,
                HttpStatusCode.Conflict => ApiOutcome.Conflict,
                HttpStatusCode.PreconditionFailed => ApiOutcome.PreconditionFailed,
                HttpStatusCode.TooManyRequests => ApiOutcome.RateLimited,
                _ => ApiOutcome.Unavailable,
            };
            return new ApiResult<T>(outcome, Message: await ProblemDetail(res, ct), ETag: res.Headers.ETag?.Tag.Trim('"'));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or NotSupportedException)
        {
            // OperationCanceledException without our token is the HttpClient timeout.
            return new ApiResult<T>(ApiOutcome.Unavailable, Message: "The ATM360 server cannot be reached.");
        }
    }

    private static async Task<string?> ProblemDetail(HttpResponseMessage res, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ApiResult<TOut> Map<TIn, TOut>(ApiResult<TIn> r, Func<TIn, TOut> f) =>
        r.IsOk ? ApiResult<TOut>.Ok(f(r.Value!), r.ETag) : new ApiResult<TOut>(r.Outcome, default, r.Message, r.ETag);

    private static string Qs(params (string Key, string? Value)[] items)
    {
        var sb = new StringBuilder();
        foreach (var (k, v) in items.Where(i => !string.IsNullOrWhiteSpace(i.Value)))
        {
            sb.Append(sb.Length == 0 ? '?' : '&').Append(k).Append('=').Append(Uri.EscapeDataString(v!));
        }

        return sb.ToString();
    }
}
