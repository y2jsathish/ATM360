using Atm360.Api.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace Atm360.Dashboard.Core.Live;

public enum LiveState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
}

/// <summary>Command changes from the hub (Phase 17J). Separate from <see cref="IDashboardLive"/> so existing implementations and test fakes are unaffected.</summary>
public interface ICommandFeed
{
    event Action<CommandDto>? CommandChanged;
}

/// <summary>Live deltas from the dashboard hub. The REST API is the source of truth; this only says "something changed".</summary>
public interface IDashboardLive : IAsyncDisposable
{
    LiveState State { get; }

    /// <summary>True when the whole-fleet group was joined; false when the caller's scope is narrower and the view must refresh by polling.</summary>
    bool HasFleetFeed { get; }

    event Action<LiveState>? StateChanged;

    event Action<AlertDto>? AlertChanged;

    event Action<IReadOnlyList<EventDto>>? EventsAccepted;

    /// <summary>An ATM's connectivity or operational state changed.</summary>
    event Action<AtmStatusChangedDto>? AtmStatusChanged;

    /// <summary>Raised after a reconnect. Deltas sent while the connection was down are lost, so views should reload.</summary>
    event Action? Resynchronise;

    Task StartAsync(CancellationToken ct);

    Task JoinAtmAsync(string terminalId, CancellationToken ct);

    Task LeaveAtmAsync(string terminalId, CancellationToken ct);
}

public sealed class DashboardLiveClient : IDashboardLive, ICommandFeed
{
    private readonly HubConnection _hub;
    private readonly HashSet<string> _atms = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public DashboardLiveClient(HubConnection hub)
    {
        _hub = hub;
        _hub.On<AlertDto>("AlertChanged", a => AlertChanged?.Invoke(a));
        _hub.On<List<EventDto>>("EventsAccepted", e => EventsAccepted?.Invoke(e));
        _hub.On<AtmStatusChangedDto>("AtmStatusChanged", c => AtmStatusChanged?.Invoke(c));
        _hub.On<CommandDto>("CommandChanged", c => CommandChanged?.Invoke(c));
        _hub.Reconnecting += _ => { Set(LiveState.Reconnecting); return Task.CompletedTask; };
        _hub.Reconnected += async _ =>
        {
            await RejoinAsync();
            Set(LiveState.Connected);
            Resynchronise?.Invoke();
        };
        _hub.Closed += _ => { Set(LiveState.Disconnected); return Task.CompletedTask; };
    }

    public LiveState State { get; private set; } = LiveState.Disconnected;

    public bool HasFleetFeed { get; private set; }

    public event Action<LiveState>? StateChanged;

    public event Action<AlertDto>? AlertChanged;

    public event Action<CommandDto>? CommandChanged;

    public event Action<IReadOnlyList<EventDto>>? EventsAccepted;

    public event Action<AtmStatusChangedDto>? AtmStatusChanged;

    public event Action? Resynchronise;

    public static HubConnection Build(Uri hubUrl, Func<Task<string?>> token, Action<Microsoft.AspNetCore.Http.Connections.Client.HttpConnectionOptions>? configure = null) =>
        new HubConnectionBuilder()
            .WithUrl(hubUrl, o =>
            {
                o.AccessTokenProvider = token;
                configure?.Invoke(o);
            })
            .WithAutomaticReconnect([TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)])
            .Build();

    public async Task StartAsync(CancellationToken ct)
    {
        Set(LiveState.Connecting);
        try
        {
            await _hub.StartAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            Set(LiveState.Disconnected);
            return;
        }

        HasFleetFeed = await TryJoinFleetAsync(ct);
        Set(LiveState.Connected);
    }

    public async Task JoinAtmAsync(string terminalId, CancellationToken ct)
    {
        lock (_gate)
        {
            _atms.Add(terminalId);
        }

        if (State == LiveState.Connected)
        {
            await _hub.InvokeAsync("JoinAtm", terminalId, ct);
        }
    }

    public async Task LeaveAtmAsync(string terminalId, CancellationToken ct)
    {
        lock (_gate)
        {
            _atms.Remove(terminalId);
        }

        if (State == LiveState.Connected)
        {
            await _hub.InvokeAsync("Leave", "atm:" + terminalId.ToUpperInvariant(), ct);
        }
    }

    public async ValueTask DisposeAsync() => await _hub.DisposeAsync();

    private async Task<bool> TryJoinFleetAsync(CancellationToken ct)
    {
        try
        {
            await _hub.InvokeAsync("JoinFleet", ct);
            return true;
        }
        catch (HubException)
        {
            return false;   // a scoped user: no fleet-wide feed
        }
    }

    private async Task RejoinAsync()
    {
        HasFleetFeed = await TryJoinFleetAsync(CancellationToken.None);
        string[] atms;
        lock (_gate)
        {
            atms = [.. _atms];
        }

        foreach (var a in atms)
        {
            try
            {
                await _hub.InvokeAsync("JoinAtm", a);
            }
            catch (HubException)
            {
                // the ATM left this user's scope while disconnected
            }
        }
    }

    private void Set(LiveState s)
    {
        State = s;
        StateChanged?.Invoke(s);
    }
}
