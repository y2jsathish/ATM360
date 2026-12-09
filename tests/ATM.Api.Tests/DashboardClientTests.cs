using Atm360.Api.Contracts;
using Atm360.Dashboard.Core.Api;
using Atm360.Dashboard.Core.Auth;
using Atm360.Dashboard.Core.Live;
using Atm360.Dashboard.Core.ViewModels;

namespace Atm360.Api.Tests;

/// <summary>The dashboard's own client and view models driven against the real API and database, with no fakes on either side.</summary>
public class DashboardClientTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    private DashboardApiClient Client(string user, string[] roles, string[]? regions = null, bool all = false)
    {
        var http = f.CreateClient();
        return new DashboardApiClient(http, new StaticTokenProvider(ApiFactory.Token(user, roles, regions, null, all)));
    }

    [SqlFact]
    public async Task The_client_reads_the_fleet_atms_and_detail_the_way_the_api_serves_them()
    {
        var region = Db.Unique("R");
        var atm = Db.SeedAtm(region, 3);
        var api = Client("v", ["Viewer"], [region]);

        var list = await api.ListAtmsAsync(new AtmQuery(Vendor: "Hyosung"), default);
        Assert.True(list.IsOk);
        Assert.Equal(atm.TerminalId, Assert.Single(list.Value!.Items).TerminalId);
        var detail = await api.GetAtmAsync(atm.TerminalId, default);
        Assert.Equal("Hyosung", detail.Value!.Summary.Vendor);
        Assert.Equal(1, (await api.GetFleetSummaryAsync(default)).Value!.TotalAtms);
        Assert.Single((await api.GetCashAttentionAsync(default)).Value!);
    }

    [SqlFact]
    public async Task Failures_map_to_outcomes_with_the_servers_explanation()
    {
        var region = Db.Unique("R");
        var atm = Db.SeedAtm(region);
        var viewer = Client("v", ["Viewer"], [region]);
        Assert.Equal(ApiOutcome.NotFound, (await viewer.GetAtmAsync("NOPE" + Guid.NewGuid().ToString("N")[..4], default)).Outcome);
        var bad = await viewer.ListAtmsAsync(new AtmQuery(Vendor: "Acme"), default);
        Assert.Equal(ApiOutcome.Invalid, bad.Outcome);
        Assert.Contains("vendor", bad.DisplayMessage, StringComparison.OrdinalIgnoreCase);
        var alert = Db.SeedAlert(atm);
        var denied = await viewer.ExecuteAlertCommandAsync(alert, AlertCommand.Acknowledge, null, null, null, default);
        Assert.Equal(ApiOutcome.Forbidden, denied.Outcome);
        var anon = new DashboardApiClient(f.CreateClient(), new StaticTokenProvider(null));
        Assert.Equal(ApiOutcome.Unauthorized, (await anon.GetFleetSummaryAsync(default)).Outcome);
    }

    [Fact]
    public async Task An_unreachable_server_is_reported_not_thrown()
    {
        var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:1/"), Timeout = TimeSpan.FromSeconds(2) };
        var r = await new DashboardApiClient(http, new StaticTokenProvider("x")).GetFleetSummaryAsync(default);
        Assert.Equal(ApiOutcome.Unavailable, r.Outcome);
    }

    [SqlFact]
    public async Task Alert_commands_round_trip_with_the_etag_and_a_stale_tag_is_refused()
    {
        var region = Db.Unique("R");
        var atm = Db.SeedAtm(region);
        var id = Db.SeedAlert(atm);
        var op = Client("olivia", ["Operator"], [region]);
        var first = (await op.GetAlertAsync(id, default)).Value!.Alert;
        var ack = await op.ExecuteAlertCommandAsync(id, AlertCommand.Acknowledge, first.ETag, "on it", null, default);
        Assert.Equal("Acknowledged", ack.Value!.State);
        var stale = await op.ExecuteAlertCommandAsync(id, AlertCommand.Resolve, first.ETag, "done", null, default);
        Assert.Equal(ApiOutcome.PreconditionFailed, stale.Outcome);
        var ok = await op.ExecuteAlertCommandAsync(id, AlertCommand.Resolve, ack.Value.ETag, "done", null, default);
        Assert.Equal("Resolved", ok.Value!.State);
    }

    [SqlFact]
    public async Task The_alerts_view_model_acknowledges_a_real_alert_and_the_audit_trail_shows_the_user()
    {
        var region = Db.Unique("R");
        var atm = Db.SeedAtm(region);
        var id = Db.SeedAlert(atm);
        var token = ApiFactory.Token("olivia", ["Operator"], [region]);
        var api = new DashboardApiClient(f.CreateClient(), new StaticTokenProvider(token));
        var user = UserInfo.FromToken(token, TimeProvider.System);
        var vm = new AlertsViewModel(api, () => user, new InlineDispatcher());
        await vm.LoadAsync(default);
        vm.Selected = vm.Items.Single();
        Assert.True(vm.AcknowledgeCommand.CanExecute(null));
        await vm.AcknowledgeCommand.ExecuteAsync(null);
        Assert.Equal("Acknowledged", vm.Items.Single().State);
        Assert.Null(vm.CommandMessage);
        Assert.Equal(1, Db.Scalar<int>("SELECT COUNT(*) FROM aud.AuditLog WHERE EntityId = @i AND Actor = N'olivia'", ("@i", id.ToString())));
    }

    [SqlFact]
    public async Task A_second_operator_acting_on_a_stale_view_is_told_and_nothing_is_overwritten()
    {
        var region = Db.Unique("R");
        var atm = Db.SeedAtm(region);
        var id = Db.SeedAlert(atm);
        VmFor(out var vmA, region, "ann");
        VmFor(out var vmB, region, "bob");
        await vmA.LoadAsync(default);
        await vmB.LoadAsync(default);
        vmA.Selected = vmA.Items.Single();
        vmB.Selected = vmB.Items.Single();
        await vmA.AcknowledgeCommand.ExecuteAsync(null);                       // Ann wins
        vmB.CommandText = "fixed";
        await vmB.ResolveCommand.ExecuteAsync(null);                           // Bob still holds the old version
        Assert.Contains("Someone else changed", vmB.CommandMessage);
        Assert.Equal(2, Db.Scalar<int>("SELECT State FROM alr.Alerts WHERE AlertUid = @i", ("@i", id)));   // still Acknowledged
    }

    private void VmFor(out AlertsViewModel vm, string region, string name)
    {
        var token = ApiFactory.Token(name, ["Operator"], [region]);
        vm = new AlertsViewModel(new DashboardApiClient(f.CreateClient(), new StaticTokenProvider(token)), () => UserInfo.FromToken(token, TimeProvider.System), new InlineDispatcher());
    }

    [SqlFact]
    public async Task The_live_client_receives_changes_joins_groups_and_a_scoped_user_has_no_fleet_feed()
    {
        var region = Db.Unique("R");
        var atm = Db.SeedAtm(region);
        var id = Db.SeedAlert(atm);
        var token = ApiFactory.Token("v", ["Viewer"], [region]);
        var hub = DashboardLiveClient.Build(new Uri(f.Server.BaseAddress, "/hubs/dashboard"), () => Task.FromResult<string?>(token), o =>
        {
            o.HttpMessageHandlerFactory = _ => f.Server.CreateHandler();
            o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
        });
        await using var live = new DashboardLiveClient(hub);
        var seen = new TaskCompletionSource<AlertDto>();
        live.AlertChanged += a => seen.TrySetResult(a);
        await live.StartAsync(default);
        Assert.Equal(LiveState.Connected, live.State);
        Assert.False(live.HasFleetFeed);                    // region-scoped: JoinFleet is refused and the client copes
        await live.JoinAtmAsync(atm.TerminalId, default);

        var op = Client("olivia", ["Operator"], [region]);
        await op.ExecuteAlertCommandAsync(id, AlertCommand.Acknowledge, null, null, null, default);
        var a = await seen.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Acknowledged", a.State);
        await live.LeaveAtmAsync(atm.TerminalId, default);
    }

    [SqlFact]
    public async Task An_unrestricted_user_gets_the_fleet_feed()
    {
        var token = ApiFactory.Token("admin", ["Viewer"], all: true);
        var hub = DashboardLiveClient.Build(new Uri(f.Server.BaseAddress, "/hubs/dashboard"), () => Task.FromResult<string?>(token), o =>
        {
            o.HttpMessageHandlerFactory = _ => f.Server.CreateHandler();
            o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
        });
        await using var live = new DashboardLiveClient(hub);
        await live.StartAsync(default);
        Assert.True(live.HasFleetFeed);
    }

    [Fact]
    public async Task The_live_client_reports_disconnected_when_the_server_is_unreachable_instead_of_throwing()
    {
        var hub = DashboardLiveClient.Build(new Uri("http://127.0.0.1:1/hubs/dashboard"), () => Task.FromResult<string?>("x"));
        await using var live = new DashboardLiveClient(hub);
        await live.StartAsync(default);
        Assert.Equal(LiveState.Disconnected, live.State);
    }
}
