using Atm360.Api.Contracts;
using Atm360.Dashboard.Core.Api;
using Atm360.Dashboard.Core.Live;

namespace Atm360.Dashboard.Tests;

public sealed class FakeApi : IDashboardApi
{
    public ApiResult<FleetSummaryDto> Fleet { get; set; } = ApiResult<FleetSummaryDto>.Ok(new FleetSummaryDto(0, [], [], [], [], [], 0, 0, 0, DateTimeOffset.UtcNow));
    public List<AtmSummaryDto> Atms { get; set; } = [];
    public Func<AtmQuery, ApiResult<PagedResult<AtmSummaryDto>>>? OnListAtms { get; set; }
    public List<AtmQuery> AtmQueries { get; } = [];
    public List<AlertDto> Alerts { get; set; } = [];
    public List<AlertQuery> AlertQueries { get; } = [];
    public Func<Guid, AlertCommand, string?, string?, DateTimeOffset?, ApiResult<AlertDto>>? OnCommand { get; set; }
    public List<(Guid Id, AlertCommand Command, string? ETag, string? Text, DateTimeOffset? Until)> Commands { get; } = [];
    public List<EventDto> Events { get; set; } = [];
    public TaskCompletionSource? FleetGate { get; set; }
    public int FleetCalls;

    public async Task<ApiResult<FleetSummaryDto>> GetFleetSummaryAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref FleetCalls);
        var gate = FleetGate;
        var result = Fleet;
        if (gate is not null)
        {
            await gate.Task;
        }

        return result;
    }

    public Task<ApiResult<IReadOnlyList<CashAttentionDto>>> GetCashAttentionAsync(CancellationToken ct) =>
        Task.FromResult(ApiResult<IReadOnlyList<CashAttentionDto>>.Ok([]));

    public Task<ApiResult<PagedResult<AtmSummaryDto>>> ListAtmsAsync(AtmQuery q, CancellationToken ct)
    {
        AtmQueries.Add(q);
        return Task.FromResult(OnListAtms?.Invoke(q) ?? ApiResult<PagedResult<AtmSummaryDto>>.Ok(new PagedResult<AtmSummaryDto>(Atms, Atms.Count, q.Page, q.PageSize)));
    }

    public Task<ApiResult<AtmDetailDto>> GetAtmAsync(string terminalId, CancellationToken ct) =>
        Task.FromResult(ApiResult<AtmDetailDto>.Ok(new AtmDetailDto(Atm(terminalId), "AE", null, null, null, null, null, null, null, [], null, null, null)));

    public Task<ApiResult<CursorPage<EventDto>>> GetEventsAsync(string terminalId, EventQuery q, CancellationToken ct)
    {
        var all = Events.OrderByDescending(e => e.Sequence).ToList();
        var skip = q.Cursor is null ? 0 : int.Parse(q.Cursor);
        var page = all.Skip(skip).Take(q.Limit).ToList();
        var next = skip + q.Limit < all.Count ? (skip + q.Limit).ToString() : null;
        return Task.FromResult(ApiResult<CursorPage<EventDto>>.Ok(new CursorPage<EventDto>(page, next)));
    }

    public Task<ApiResult<IReadOnlyList<HealthPointDto>>> GetHealthHistoryAsync(string terminalId, DateTimeOffset? from, CancellationToken ct) =>
        Task.FromResult(ApiResult<IReadOnlyList<HealthPointDto>>.Ok([]));

    public Task<ApiResult<PagedResult<AlertDto>>> ListAlertsAsync(AlertQuery q, CancellationToken ct)
    {
        AlertQueries.Add(q);
        return Task.FromResult(ApiResult<PagedResult<AlertDto>>.Ok(new PagedResult<AlertDto>(Alerts, Alerts.Count, q.Page, q.PageSize)));
    }

    public Task<ApiResult<AlertDetailDto>> GetAlertAsync(Guid alertId, CancellationToken ct)
    {
        var a = Alerts.FirstOrDefault(x => x.AlertId == alertId);
        return Task.FromResult(a is null ? new ApiResult<AlertDetailDto>(ApiOutcome.NotFound) : ApiResult<AlertDetailDto>.Ok(new AlertDetailDto(a, [])));
    }

    public Task<ApiResult<AlertDto>> ExecuteAlertCommandAsync(Guid alertId, AlertCommand command, string? etag, string? text, DateTimeOffset? until, CancellationToken ct)
    {
        Commands.Add((alertId, command, etag, text, until));
        return Task.FromResult(OnCommand?.Invoke(alertId, command, etag, text, until) ?? new ApiResult<AlertDto>(ApiOutcome.Unavailable));
    }

    public static AtmSummaryDto Atm(string id, string state = "InService") =>
        new(id, "NCR", "M", "Branch", "Dubai", "DXB", "Standard", "Connected", state, DateTimeOffset.UtcNow, false, 90, "Healthy", DateTimeOffset.UtcNow, 0);

    public static AlertDto Alert(Guid? id = null, string state = "Open", string severity = "Major", string etag = "e1", DateTimeOffset? lastSeen = null) =>
        new(id ?? Guid.NewGuid(), "T1", "CashDispenser", "CashLow", "Cash low", severity, state, null, 1, DateTimeOffset.UtcNow, lastSeen ?? DateTimeOffset.UtcNow, null, null, null, null, null, etag);

    public static EventDto Event(string terminal, long seq, string severity = "Warning") =>
        new(Guid.NewGuid(), terminal, "CashDispenser", "CashDispenser", "NCR", "Execute", "CashLow", severity, null, DateTimeOffset.UtcNow.AddMinutes(-60 + seq), seq, false, null, null);
}

public sealed class FakeLive : IDashboardLive
{
    public LiveState State { get; set; } = LiveState.Connected;
    public bool HasFleetFeed { get; set; } = true;
    public event Action<LiveState>? StateChanged;
    public event Action<AlertDto>? AlertChanged;
    public event Action<IReadOnlyList<EventDto>>? EventsAccepted;
    public event Action<AtmStatusChangedDto>? AtmStatusChanged;
    public event Action? Resynchronise;
    public List<string> Joined { get; } = [];
    public List<string> Left { get; } = [];
    public bool Started;
    public Task StartAsync(CancellationToken ct) { Started = true; return Task.CompletedTask; }
    public Task JoinAtmAsync(string t, CancellationToken ct) { Joined.Add(t); return Task.CompletedTask; }
    public Task LeaveAtmAsync(string t, CancellationToken ct) { Left.Add(t); return Task.CompletedTask; }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public void Raise(AlertDto a) => AlertChanged?.Invoke(a);
    public void Raise(IReadOnlyList<EventDto> e) => EventsAccepted?.Invoke(e);
    public void Raise(AtmStatusChangedDto c) => AtmStatusChanged?.Invoke(c);
    public void RaiseResync() => Resynchronise?.Invoke();
    public void RaiseState(LiveState s) { State = s; StateChanged?.Invoke(s); }
    public int EventSubscribers => EventsAccepted?.GetInvocationList().Length ?? 0;
}
