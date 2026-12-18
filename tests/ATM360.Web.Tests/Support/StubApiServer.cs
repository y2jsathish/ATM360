using System.Net;
using System.Net.Sockets;
using Atm360.Api.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Atm360.Web.Tests.Support;

public sealed class StubHub : Hub
{
    public static readonly List<string> Tokens = [];

    public static readonly List<string> Joins = [];

    public override Task OnConnectedAsync()
    {
        // WebSockets carry the token in the query string, other transports in the Authorization header; the real hub accepts both.
        var req = Context.GetHttpContext()!.Request;
        var token = req.Query["access_token"].ToString();
        if (string.IsNullOrEmpty(token)) { token = req.Headers.Authorization.ToString().Replace("Bearer ", string.Empty); }
        lock (Tokens) { Tokens.Add(token); }
        return base.OnConnectedAsync();
    }

    public Task JoinFleet()
    {
        lock (Joins) { Joins.Add("fleet"); }
        return Groups.AddToGroupAsync(Context.ConnectionId, "fleet");
    }

    public Task JoinAtm(string terminalId)
    {
        lock (Joins) { Joins.Add("atm:" + terminalId); }
        return Groups.AddToGroupAsync(Context.ConnectionId, "atm:" + terminalId.ToUpperInvariant());
    }

    public Task Leave(string group) => Groups.RemoveFromGroupAsync(Context.ConnectionId, group);
}

/// <summary>
/// A stand-in for the ATM360 user API that speaks the real contract types (Atm360.Api.Contracts) over real HTTP and a real SignalR hub. It is NOT the real
/// ATM360.Api: tests using it prove the portal's HTTP and hub client behaviour, not the server's.
/// </summary>
public sealed class StubApiServer : IAsyncDisposable
{
    public const string GoodToken = "good-token";

    private WebApplication? _app;

    public int Port { get; }

    public bool DatabaseDown { get; set; }

    public Uri BaseUri => new($"http://127.0.0.1:{Port}/");

    public StubApiServer(int? port = null)
    {
        if (port is null)
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            Port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
        }
        else
        {
            Port = port.Value;
        }
    }

    public async Task StartAsync()
    {
        var b = WebApplication.CreateBuilder();
        b.WebHost.UseUrls($"http://127.0.0.1:{Port}");
        b.Logging.ClearProviders();
        b.Services.AddSignalR();
        _app = b.Build();
        _app.MapHub<StubHub>("/hubs/dashboard");
        _app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api"))
            {
                if (ctx.Request.Headers.Authorization != $"Bearer {GoodToken}") { ctx.Response.StatusCode = 401; return; }
                if (DatabaseDown) { ctx.Response.StatusCode = 503; return; }
            }

            await next();
        });
        var api = _app.MapGroup("/api/v1");
        api.MapGet("/fleet/summary", () => new FleetSummaryDto(2, [new("InService", 2)], [new("Connected", 2)], [new("Healthy", 2)], [new("North", 2)], [new("DieboldNixdorf", 2)], 0, 0, 0, DateTimeOffset.UtcNow));
        api.MapGet("/atms", (int? page, int? pageSize) => new PagedResult<AtmSummaryDto>([FakeApi.Atm("DN200V-LAB01", "DieboldNixdorf", "Connected", "Healthy", 95)], 1, page ?? 1, pageSize ?? 50));
        api.MapGet("/devices", (string? sort, string? dir, string? deviceClass) => new PagedResult<DeviceRowDto>([FakeApi.Dev("CDM", "CashDispenser", "Online", "Raised", 12)], 1, 1, 50));
        api.MapGet("/events", () => new CursorPage<EventDto>([], null));
        api.MapGet("/ingest/quarantine", () => Results.Problem("The API database login cannot read evt.QuarantinedEvents.", statusCode: 503));
        api.MapGet("/atms/{id}/cash-units", (string id) => Array.Empty<CashAcceptorUnitView>());
        _app.MapGet("/health/ready", () => DatabaseDown ? Results.StatusCode(503) : Results.Text("Healthy"));
        await _app.StartAsync();
    }

    public async Task SendAsync<T>(string method, T payload, string? group = null)
    {
        var hub = _app!.Services.GetRequiredService<IHubContext<StubHub>>();
        if (group is null) { await hub.Clients.All.SendAsync(method, payload); }
        else { await hub.Clients.Group(group).SendAsync(method, payload); }
    }

    public async Task StopAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _app = null;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
