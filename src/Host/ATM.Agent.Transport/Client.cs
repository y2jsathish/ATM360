using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atm360.Api.Contracts;

namespace Atm360.Agent.Transport;

public enum SendOutcome
{
    Ok,

    /// <summary>The network or the server is struggling (timeout, connection error, 408, 429, 5xx). Retry the same batch later.</summary>
    Transient,

    /// <summary>The server understood the request and refuses this batch (400 and other 4xx). Retrying it unchanged will not help.</summary>
    Rejected,

    /// <summary>The server does not accept this agent (certificate refused, terminal unknown). Needs a person; retry slowly.</summary>
    Refused,
}

public sealed record SendResult(SendOutcome Outcome, IngestEventsResult? Result = null, TimeSpan? RetryAfter = null, string? Message = null);

public sealed record HeartbeatSendResult(bool Ok, DateTimeOffset? ServerUtc, string? Message = null);

public interface IIngestClient
{
    Task<SendResult> SendEventsAsync(string terminalId, IReadOnlyList<IngestEventDto> events, CancellationToken ct);

    Task<HeartbeatSendResult> SendHeartbeatAsync(HeartbeatRequest request, CancellationToken ct);
}

public sealed class HttpIngestClient(HttpClient http) : IIngestClient, IHostSnapshotClient, ICashLevelClient, ICashAcceptorClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<SendResult> SendEventsAsync(string terminalId, IReadOnlyList<IngestEventDto> events, CancellationToken ct)
    {
        try
        {
            using var res = await http.PostAsJsonAsync("api/v1/ingest/events", new IngestEventsRequest { TerminalId = terminalId, Events = [.. events] }, Json, ct);
            if (res.IsSuccessStatusCode)
            {
                var body = await res.Content.ReadFromJsonAsync<IngestEventsResult>(Json, ct);
                return body is null ? new SendResult(SendOutcome.Transient, Message: "empty answer") : new SendResult(SendOutcome.Ok, body);
            }

            var message = $"{(int)res.StatusCode} {res.ReasonPhrase}";
            return res.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound => new SendResult(SendOutcome.Refused, Message: message),
                HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests => new SendResult(SendOutcome.Transient, RetryAfter: RetryAfter(res), Message: message),
                >= HttpStatusCode.InternalServerError => new SendResult(SendOutcome.Transient, RetryAfter: RetryAfter(res), Message: message),
                _ => new SendResult(SendOutcome.Rejected, Message: message),
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException or NotSupportedException && !ct.IsCancellationRequested)
        {
            return new SendResult(SendOutcome.Transient, Message: ex.GetBaseException().Message);
        }
    }

    public async Task<HeartbeatSendResult> SendHeartbeatAsync(HeartbeatRequest request, CancellationToken ct)
    {
        try
        {
            using var res = await http.PostAsJsonAsync("api/v1/ingest/heartbeat", request, Json, ct);
            if (!res.IsSuccessStatusCode)
            {
                return new HeartbeatSendResult(false, null, $"{(int)res.StatusCode} {res.ReasonPhrase}");
            }

            var body = await res.Content.ReadFromJsonAsync<HeartbeatResult>(Json, ct);
            return new HeartbeatSendResult(true, body?.ServerUtc);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException or NotSupportedException && !ct.IsCancellationRequested)
        {
            return new HeartbeatSendResult(false, null, ex.GetBaseException().Message);
        }
    }

    public async Task<HostSnapshotSendResult> SendHostSnapshotAsync(string terminalId, HostSnapshotDto snapshot, CancellationToken ct)
    {
        try
        {
            using var res = await http.PostAsJsonAsync("api/v1/ingest/host", new HostSnapshotRequest { TerminalId = terminalId, Snapshot = snapshot }, Json, ct);
            if (res.IsSuccessStatusCode)
            {
                return new HostSnapshotSendResult(true);
            }

            var message = $"{(int)res.StatusCode} {res.ReasonPhrase}";
            return new HostSnapshotSendResult(false, Permanent: res.StatusCode == HttpStatusCode.BadRequest, Message: message);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or NotSupportedException && !ct.IsCancellationRequested)
        {
            return new HostSnapshotSendResult(false, Message: ex.GetBaseException().Message);
        }
    }

    public async Task<HostSnapshotSendResult> SendCashLevelsAsync(string terminalId, CashLevelReport report, CancellationToken ct)
    {
        try
        {
            using var res = await http.PostAsJsonAsync("api/v1/ingest/cash", new CashLevelReportRequest { TerminalId = terminalId, ObservedUtc = report.ObservedUtc, Units = [.. report.Units], Source = report.Source }, Json, ct);
            if (res.IsSuccessStatusCode)
            {
                return new HostSnapshotSendResult(true);
            }

            return new HostSnapshotSendResult(false, Permanent: res.StatusCode == HttpStatusCode.BadRequest, Message: $"{(int)res.StatusCode} {res.ReasonPhrase}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or NotSupportedException && !ct.IsCancellationRequested)
        {
            return new HostSnapshotSendResult(false, Message: ex.GetBaseException().Message);
        }
    }

    public async Task<HostSnapshotSendResult> SendCashAcceptorUnitsAsync(string terminalId, CashAcceptorReport report, CancellationToken ct)
    {
        try
        {
            using var res = await http.PostAsJsonAsync("api/v1/ingest/cash-units", new CashAcceptorSnapshotRequest { TerminalId = terminalId, ObservedUtc = report.ObservedUtc, Units = [.. report.Units], Source = report.Source }, Json, ct);
            if (res.IsSuccessStatusCode)
            {
                return new HostSnapshotSendResult(true);
            }

            return new HostSnapshotSendResult(false, Permanent: res.StatusCode == HttpStatusCode.BadRequest, Message: $"{(int)res.StatusCode} {res.ReasonPhrase}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or NotSupportedException && !ct.IsCancellationRequested)
        {
            return new HostSnapshotSendResult(false, Message: ex.GetBaseException().Message);
        }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage res)
    {
        var h = res.Headers.RetryAfter;
        if (h?.Delta is { } d)
        {
            return d;
        }

        return h?.Date is { } at ? at - DateTimeOffset.UtcNow : null;
    }
}
