using Atm360.Api.Contracts;
using Atm360.Web.Services.Auth;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace Atm360.Web.Services.Live;

public enum LiveState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
}

public interface ILiveFeed : IAsyncDisposable
{
    LiveState State { get; }

    bool HasFleetFeed { get; }

    DateTimeOffset? LastMessageUtc { get; }

    event Action<LiveState>? StateChanged;

    event Action<AlertDto>? AlertChanged;

    event Action<IReadOnlyList<EventDto>>? EventsAccepted;

    event Action<AtmStatusChangedDto>? AtmStatusChanged;

    event Action<HeartbeatSeenDto>? HeartbeatSeen;

    event Action<HealthChangedDto>? HealthChanged;

    /// <summary>Raised after a reconnect. Pushes sent while disconnected are lost, so views must reload from REST.</summary>
    event Action? Resynchronise;

    Task StartAsync(CancellationToken ct);

    Task JoinAtmAsync(string terminalId, CancellationToken ct);

    Task LeaveAtmAsync(string terminalId, CancellationToken ct);
}

/// <summary>One hub connection per browser circuit, using the signed-in user's own token, so hub group authorisation is the user's own scope.</summary>
public sealed class LiveFeed : ILiveFeed
{
    private readonly HubConnection _hub;
    private readonly LiveGuard _guard;
    private readonly TimeProvider _time;
    private readonly ILogger<LiveFeed> _log;
    private readonly HashSet<string> _atms = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public LiveFeed(HubConnection hub, LiveGuard guard, TimeProvider time, ILogger<LiveFeed> log)
    {
        _hub = hub;
        _guard = guard;
        _time = time;
        _log = log;
        _hub.On<AlertDto>("AlertChanged", a => Touch(() => { if (_guard.AcceptAlert(a)) { AlertChanged?.Invoke(a); } }));
        _hub.On<List<EventDto>>("EventsAccepted", list => Touch(() =>
        {
            var fresh = list.Where(_guard.AcceptEvent).ToList();
            if (fresh.Count > 0)
            {
                EventsAccepted?.Invoke(fresh);
            }
        }));
        _hub.On<AtmStatusChangedDto>("AtmStatusChanged", c => Touch(() => { if (_guard.AcceptStatus(c)) { AtmStatusChanged?.Invoke(c); } }));
        _hub.On<HeartbeatSeenDto>("HeartbeatSeen", h => Touch(() => { if (_guard.AcceptHeartbeat(h)) { HeartbeatSeen?.Invoke(h); } }));
        _hub.On<HealthChangedDto>("HealthChanged", h => Touch(() => { if (_guard.AcceptHealth(h)) { HealthChanged?.Invoke(h); } }));
        _hub.Reconnecting += _ => { Set(LiveState.Reconnecting); return Task.CompletedTask; };
        _hub.Reconnected += async _ =>
        {
            _guard.ResetOrdering();
            await RejoinAsync(CancellationToken.None);
            Set(LiveState.Connected);
            Resynchronise?.Invoke();
        };
        _hub.Closed += _ => { Set(LiveState.Disconnected); return Task.CompletedTask; };
    }

    public LiveState State { get; private set; }

    public bool HasFleetFeed { get; private set; }

    public DateTimeOffset? LastMessageUtc { get; private set; }

    public event Action<LiveState>? StateChanged;

    public event Action<AlertDto>? AlertChanged;

    public event Action<IReadOnlyList<EventDto>>? EventsAccepted;

    public event Action<AtmStatusChangedDto>? AtmStatusChanged;

    public event Action<HeartbeatSeenDto>? HeartbeatSeen;

    public event Action<HealthChangedDto>? HealthChanged;

    public event Action? Resynchronise;

    private void Touch(Action a)
    {
        LastMessageUtc = _time.GetUtcNow();
        try
        {
            a();
        }
        catch (Exception e)
        {
            // A faulty subscriber must not kill the hub callback.
            _log.LogWarning(e, "A live-update subscriber failed.");
        }
    }

    private void Set(LiveState s)
    {
        if (State == s)
        {
            return;
        }

        State = s;
        StateChanged?.Invoke(s);
    }

    public async Task StartAsync(CancellationToken ct)
    {
        Set(LiveState.Connecting);
        try
        {
            await _hub.StartAsync(ct);
            await RejoinAsync(ct);
            Set(LiveState.Connected);
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or TaskCanceledException or HubException)
        {
            _log.LogWarning("Live connection could not start: {Type}", e.GetType().Name);
            Set(LiveState.Disconnected);
            _ = RetryStartLoopAsync(ct);
        }
    }

    private async Task RetryStartLoopAsync(CancellationToken ct)
    {
        var policy = new ExponentialBackoffPolicy();
        long n = 1;
        while (!ct.IsCancellationRequested && _hub.State == HubConnectionState.Disconnected)
        {
            try
            {
                await Task.Delay(policy.NextRetryDelay(new RetryContext { PreviousRetryCount = n++ }) ?? TimeSpan.FromSeconds(30), ct);
                Set(LiveState.Connecting);
                await _hub.StartAsync(ct);
                await RejoinAsync(ct);
                Set(LiveState.Connected);
                Resynchronise?.Invoke();
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e) when (e is HttpRequestException or InvalidOperationException or HubException)
            {
                Set(LiveState.Disconnected);
            }
        }
    }

    private async Task RejoinAsync(CancellationToken ct)
    {
        try
        {
            await _hub.InvokeAsync("JoinFleet", ct);
            HasFleetFeed = true;
        }
        catch (HubException)
        {
            HasFleetFeed = false; // a scoped user cannot join the whole fleet; views fall back to polling
        }

        string[] atms;
        lock (_gate)
        {
            atms = [.. _atms];
        }

        foreach (var a in atms)
        {
            try
            {
                await _hub.InvokeAsync("JoinAtm", a, ct);
            }
            catch (HubException)
            {
                // outside scope or removed; ignore
            }
        }
    }

    public async Task JoinAtmAsync(string terminalId, CancellationToken ct)
    {
        lock (_gate)
        {
            _atms.Add(terminalId);
        }

        if (_hub.State == HubConnectionState.Connected)
        {
            try
            {
                await _hub.InvokeAsync("JoinAtm", terminalId, ct);
            }
            catch (HubException)
            {
                // not visible to this user
            }
        }
    }

    public async Task LeaveAtmAsync(string terminalId, CancellationToken ct)
    {
        lock (_gate)
        {
            _atms.Remove(terminalId);
        }

        if (_hub.State == HubConnectionState.Connected)
        {
            try
            {
                await _hub.InvokeAsync("Leave", "atm:" + terminalId.ToUpperInvariant(), ct);
            }
            catch (HubException)
            {
                // best effort
            }
        }
    }

    public ValueTask DisposeAsync() => _hub.DisposeAsync();
}

public static class LiveFeedFactory
{
    public static HubConnection Build(Uri hubUrl, TokenStore tokens, System.Net.Security.RemoteCertificateValidationCallback? validator)
    {
        return new HubConnectionBuilder()
            .WithUrl(hubUrl, o =>
            {
                o.AccessTokenProvider = () => Task.FromResult(tokens.HasToken ? tokens.AccessToken : null);
                if (validator is not null)
                {
                    o.HttpMessageHandlerFactory = _ =>
                    {
                        var h = new SocketsHttpHandler();
                        h.SslOptions.RemoteCertificateValidationCallback = validator;
                        return h;
                    };
                    o.WebSocketConfiguration = ws => ws.RemoteCertificateValidationCallback = validator;
                }
            })
            .WithAutomaticReconnect(new ExponentialBackoffPolicy())
            .Build();
    }
}
