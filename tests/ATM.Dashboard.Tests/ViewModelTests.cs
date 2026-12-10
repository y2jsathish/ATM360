using Atm360.Api.Contracts;
using Atm360.Dashboard.Core.Api;
using Atm360.Dashboard.Core.Auth;
using Atm360.Dashboard.Core.Live;
using Atm360.Dashboard.Core.ViewModels;

namespace Atm360.Dashboard.Tests;

public class UserInfoTests
{
    private static string Jwt(string payloadJson) =>
        "h." + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(payloadJson)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".s";

    [Fact]
    public void Roles_and_name_are_read_from_the_payload()
    {
        var u = UserInfo.FromToken(Jwt("""{"preferred_username":"olivia","roles":["Operator","Viewer"],"exp":4102444800}"""), TimeProvider.System);
        Assert.Equal("olivia", u.Name);
        Assert.True(u.CanOperate);
        Assert.False(u.CanSupervise);
        Assert.False(u.IsExpired);
    }

    [Fact]
    public void A_single_string_role_and_supervisor_rank_work()
    {
        var u = UserInfo.FromToken(Jwt("""{"preferred_username":"s","roles":"Supervisor"}"""), TimeProvider.System);
        Assert.True(u.CanSupervise && u.CanOperate);
    }

    [Fact]
    public void Viewer_and_auditor_can_do_nothing_and_unknown_roles_count_for_nothing()
    {
        Assert.False(UserInfo.FromToken(Jwt("""{"roles":["Viewer","Auditor","Root"]}"""), TimeProvider.System).CanOperate);
    }

    [Fact]
    public void An_expired_token_is_flagged()
    {
        Assert.True(UserInfo.FromToken(Jwt("""{"roles":["Viewer"],"exp":1000}"""), TimeProvider.System).IsExpired);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nodots")]
    [InlineData("a.!!!.c")]
    [InlineData("a.e30.c")]
    public void Garbage_never_throws(string? token)
    {
        var u = UserInfo.FromToken(token, TimeProvider.System);
        Assert.False(u.CanOperate);
    }
}

public class FleetAndAtmListTests
{
    [Fact]
    public async Task Fleet_loads_the_summary_and_shows_a_failure_message_when_the_server_is_down()
    {
        var api = new FakeApi();
        var vm = new FleetViewModel(api);
        await vm.LoadAsync(default);
        Assert.NotNull(vm.Summary);
        Assert.Null(vm.ErrorMessage);
        Assert.NotNull(vm.LastUpdatedUtc);

        api.Fleet = new ApiResult<FleetSummaryDto>(ApiOutcome.Unavailable);
        await vm.LoadAsync(default);
        Assert.Contains("cannot be reached", vm.ErrorMessage);
        Assert.NotNull(vm.Summary);   // the last good data stays on screen
    }

    [Fact]
    public async Task A_slow_older_response_never_overwrites_a_newer_one()
    {
        var gate = new TaskCompletionSource();
        var api = new FakeApi { FleetGate = gate };
        api.Fleet = ApiResult<FleetSummaryDto>.Ok(new FleetSummaryDto(1, [], [], [], [], [], 0, 0, 0, DateTimeOffset.UtcNow));
        var vm = new FleetViewModel(api);
        var slow = vm.LoadAsync(default);                       // takes the "old" snapshot (1 ATM), waits at the gate
        api.FleetGate = null;
        api.Fleet = ApiResult<FleetSummaryDto>.Ok(new FleetSummaryDto(2, [], [], [], [], [], 0, 0, 0, DateTimeOffset.UtcNow));
        await vm.LoadAsync(default);                            // newer call finishes first
        Assert.Equal(2, vm.Summary!.TotalAtms);
        Assert.False(vm.IsBusy);
        Assert.False(slow.IsCompleted);                         // the old call is still waiting at the gate
        gate.SetResult();
        await slow;                                             // now the old response arrives, late
        Assert.Equal(2, vm.Summary!.TotalAtms);                 // and is discarded
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Atm_list_sends_filters_pages_and_resets_to_page_one_when_filters_change()
    {
        var api = new FakeApi { Atms = [FakeApi.Atm("A"), FakeApi.Atm("B")] };
        api.OnListAtms = q => ApiResult<PagedResult<AtmSummaryDto>>.Ok(new PagedResult<AtmSummaryDto>(api.Atms, 120, q.Page, q.PageSize));
        var opened = new List<string>();
        var vm = new AtmListViewModel(api, opened.Add) { PageSize = 50 };
        await vm.LoadAsync(default);
        Assert.Equal(3, vm.PageCount);
        Assert.False(vm.PreviousPageCommand.CanExecute(null));
        Assert.True(vm.NextPageCommand.CanExecute(null));

        await vm.NextPageCommand.ExecuteAsync(null);
        Assert.Equal(2, api.AtmQueries.Last().Page);

        vm.Search = "dubai";
        vm.Operational = "OutOfService";
        await vm.ApplyFiltersCommand.ExecuteAsync(null);
        var q = api.AtmQueries.Last();
        Assert.Equal((1, "dubai", "OutOfService"), (q.Page, q.Search, q.Operational));

        await vm.ClearFiltersCommand.ExecuteAsync(null);
        Assert.Null(api.AtmQueries.Last().Search);

        vm.OpenCommand.Execute(api.Atms[1]);
        Assert.Equal(["B"], opened);
    }

    [Fact]
    public async Task Atm_list_keeps_the_page_on_screen_when_a_reload_fails()
    {
        var api = new FakeApi { Atms = [FakeApi.Atm("A")] };
        var vm = new AtmListViewModel(api, _ => { });
        await vm.LoadAsync(default);
        api.OnListAtms = _ => new ApiResult<PagedResult<AtmSummaryDto>>(ApiOutcome.Forbidden);
        await vm.LoadAsync(default);
        Assert.Single(vm.Items);
        Assert.Contains("role", vm.ErrorMessage);
    }
}

public class AtmDetailTests
{
    [Fact]
    public async Task Opening_joins_the_live_group_and_leaving_or_switching_leaves_it()
    {
        var api = new FakeApi { Events = [.. Enumerable.Range(1, 3).Select(i => FakeApi.Event("A", i))] };
        var live = new FakeLive();
        var vm = new AtmDetailViewModel(api, live, new InlineDispatcher());
        await vm.OpenAsync("A", default);
        Assert.Equal(["A"], live.Joined);
        Assert.Equal(3, vm.Events.Count);
        Assert.Equal(1, live.EventSubscribers);

        await vm.OpenAsync("B", default);
        Assert.Equal(["A"], live.Left);
        Assert.Equal(["A", "B"], live.Joined);
        Assert.Equal(1, live.EventSubscribers);   // never two subscriptions

        await vm.CloseAsync();
        Assert.Equal(["A", "B"], live.Left);
        Assert.Equal(0, live.EventSubscribers);
    }

    [Fact]
    public async Task More_events_append_without_duplicates()
    {
        var api = new FakeApi { Events = [.. Enumerable.Range(1, 120).Select(i => FakeApi.Event("A", i))] };
        var vm = new AtmDetailViewModel(api, new FakeLive(), new InlineDispatcher());
        await vm.OpenAsync("A", default);
        Assert.Equal(50, vm.Events.Count);
        Assert.True(vm.HasMoreEvents);
        await vm.LoadMoreEventsCommand.ExecuteAsync(null);
        await vm.LoadMoreEventsCommand.ExecuteAsync(null);
        Assert.Equal(120, vm.Events.Count);
        Assert.Equal(120, vm.Events.Select(e => e.EventId).Distinct().Count());
        Assert.False(vm.HasMoreEvents);
        Assert.Equal(120, vm.Events[0].Sequence);   // newest first
    }

    [Fact]
    public async Task Live_events_go_to_the_top_for_this_atm_only_without_duplicates_and_within_the_cap()
    {
        var api = new FakeApi { Events = [FakeApi.Event("A", 1)] };
        var live = new FakeLive();
        var vm = new AtmDetailViewModel(api, live, new InlineDispatcher());
        await vm.OpenAsync("A", default);

        var fresh = FakeApi.Event("A", 2, "Critical");
        live.Raise([fresh, FakeApi.Event("OTHER", 3)]);
        live.Raise([fresh]);   // redelivered
        Assert.Equal([2L, 1L], vm.Events.Select(e => e.Sequence).ToArray());

        live.Raise([.. Enumerable.Range(10, AtmDetailViewModel.MaxEvents + 20).Select(i => FakeApi.Event("A", i))]);
        Assert.Equal(AtmDetailViewModel.MaxEvents, vm.Events.Count);
        Assert.Equal(AtmDetailViewModel.MaxEvents + 29, vm.Events[0].Sequence);
    }

    [Fact]
    public async Task The_severity_filter_also_filters_live_events()
    {
        var live = new FakeLive();
        var vm = new AtmDetailViewModel(new FakeApi(), live, new InlineDispatcher()) { MinSeverity = "Major" };
        await vm.OpenAsync("A", default);
        live.Raise([FakeApi.Event("A", 1, "Warning"), FakeApi.Event("A", 2, "Critical")]);
        Assert.Equal([2L], vm.Events.Select(e => e.Sequence).ToArray());
    }
}

public class AlertsTests
{
    private static AlertsViewModel Make(FakeApi api, string role = "Operator") =>
        new(api, () => new UserInfo("u", new HashSet<string> { role }, false), new InlineDispatcher());

    [Fact]
    public async Task Commands_are_offered_by_state_and_role()
    {
        var open = FakeApi.Alert(state: "Open");
        var api = new FakeApi { Alerts = [open] };
        var op = Make(api);
        await op.LoadAsync(default);
        op.Selected = op.Items[0];
        Assert.True(op.AcknowledgeCommand.CanExecute(null));
        Assert.False(op.ResolveCommand.CanExecute(null));      // needs a reason
        op.CommandText = "replenished";
        Assert.True(op.ResolveCommand.CanExecute(null));
        Assert.False(op.SuppressCommand.CanExecute(null));      // supervisors only
        Assert.False(op.ReopenCommand.CanExecute(null));        // only resolved alerts

        var sup = Make(api, "Supervisor");
        await sup.LoadAsync(default);
        sup.Selected = sup.Items[0];
        sup.CommandText = "maintenance";
        Assert.True(sup.SuppressCommand.CanExecute(null));

        var viewer = Make(api, "Viewer");
        await viewer.LoadAsync(default);
        viewer.Selected = viewer.Items[0];
        Assert.False(viewer.AcknowledgeCommand.CanExecute(null));
    }

    [Fact]
    public async Task Acknowledge_sends_the_etag_the_user_saw_and_updates_the_row()
    {
        var a = FakeApi.Alert(state: "Open", etag: "v1");
        var api = new FakeApi { Alerts = [a] };
        api.OnCommand = (id, cmd, etag, text, until) =>
        {
            api.Alerts = [a with { State = "Acknowledged", ETag = "v2" }];   // the server now holds the new state
            return ApiResult<AlertDto>.Ok(api.Alerts[0], "v2");
        };
        var vm = Make(api);
        await vm.LoadAsync(default);
        vm.Selected = vm.Items[0];
        await vm.AcknowledgeCommand.ExecuteAsync(null);
        var sent = Assert.Single(api.Commands);
        Assert.Equal((a.AlertId, AlertCommand.Acknowledge, "v1"), (sent.Id, sent.Command, sent.ETag));
        Assert.Equal("Acknowledged", vm.Items[0].State);
        Assert.Null(vm.CommandMessage);
    }

    [Fact]
    public async Task A_stale_etag_explains_itself_and_reloads_the_alert()
    {
        var a = FakeApi.Alert(state: "Open", etag: "old");
        var api = new FakeApi { Alerts = [a] };
        api.OnCommand = (_, _, _, _, _) =>
        {
            api.Alerts = [a with { State = "Resolved", ETag = "new" }];   // someone else resolved it
            return new ApiResult<AlertDto>(ApiOutcome.PreconditionFailed);
        };
        var vm = Make(api);
        vm.StateFilter = "All";
        await vm.LoadAsync(default);
        vm.Selected = vm.Items[0];
        await vm.AcknowledgeCommand.ExecuteAsync(null);
        Assert.Contains("Someone else changed", vm.CommandMessage);
        Assert.Equal("Resolved", Assert.Single(vm.Items).State);   // the list now shows what the server holds
        Assert.Equal("new", vm.Items[0].ETag);
    }

    [Fact]
    public async Task Suppress_sends_a_future_time_and_the_reason()
    {
        var a = FakeApi.Alert();
        var api = new FakeApi { Alerts = [a] };
        api.OnCommand = (_, _, _, _, _) =>
        {
            api.Alerts = [a with { State = "Suppressed" }];
            return ApiResult<AlertDto>.Ok(api.Alerts[0]);
        };
        var vm = Make(api, "Supervisor");
        await vm.LoadAsync(default);
        vm.Selected = vm.Items[0];
        vm.CommandText = "planned replenishment";
        vm.SuppressHours = 2;
        await vm.SuppressCommand.ExecuteAsync(null);
        var sent = api.Commands.Single();
        Assert.Equal("planned replenishment", sent.Text);
        Assert.InRange((sent.Until!.Value - DateTimeOffset.UtcNow).TotalMinutes, 118, 121);
    }

    [Fact]
    public async Task Live_changes_update_insert_and_remove_rows_according_to_the_filter()
    {
        var a = FakeApi.Alert(severity: "Major");
        var api = new FakeApi { Alerts = [a] };
        var vm = Make(api);
        await vm.LoadAsync(default);

        vm.OnAlertChanged(a with { State = "Acknowledged", ETag = "e2" });
        Assert.Equal("Acknowledged", vm.Items.Single().State);

        var critical = FakeApi.Alert(severity: "Critical");
        vm.OnAlertChanged(critical);
        Assert.Equal(critical.AlertId, vm.Items[0].AlertId);    // more severe goes first
        Assert.Equal(2, vm.Total);

        vm.OnAlertChanged(a with { State = "Resolved" });        // no longer live: leaves the list
        Assert.Equal([critical.AlertId], vm.Items.Select(i => i.AlertId).ToArray());
        Assert.Equal(1, vm.Total);

        vm.StateFilter = "All";
        vm.OnAlertChanged(a with { State = "Resolved" });        // matches "All": appears
        Assert.Equal(2, vm.Items.Count);
    }

    [Fact]
    public async Task Live_changes_for_unseen_alerts_are_ignored_on_later_pages()
    {
        var api = new FakeApi { Alerts = [FakeApi.Alert()] };
        var vm = Make(api);
        await vm.LoadAsync(default);
        vm.Page = 2;
        vm.OnAlertChanged(FakeApi.Alert());
        Assert.Single(vm.Items);
    }

    [Fact]
    public async Task Changing_the_filter_goes_back_to_page_one_and_the_query_carries_it()
    {
        var api = new FakeApi();
        var vm = Make(api);
        vm.Page = 3;
        vm.StateFilter = "Resolved";
        vm.MinSeverity = "Major";
        Assert.Equal(1, vm.Page);
        await vm.LoadAsync(default);
        var q = api.AlertQueries.Last();
        Assert.Equal(("Resolved", "Major", 1), (q.State, q.MinSeverity, q.Page));
    }
}

public class ShellTests
{
    private static (ShellViewModel Shell, FakeApi Api, FakeLive Live) Make(string role = "Operator")
    {
        var api = new FakeApi { Atms = [FakeApi.Atm("A")] };
        var live = new FakeLive();
        var jwt = "h." + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($$"""{"preferred_username":"olivia","roles":["{{role}}"]}""")).TrimEnd('=') + ".s";
        var shell = new ShellViewModel(api, live, new StaticTokenProvider(jwt), new InlineDispatcher(), new DashboardOptions { RefreshSeconds = 3600 }, TimeProvider.System);
        return (shell, api, live);
    }

    [Fact]
    public async Task Start_reads_the_user_starts_the_live_feed_and_loads_the_first_page()
    {
        var (shell, api, live) = Make();
        await shell.StartAsync(default);
        Assert.Equal("olivia", shell.User.Name);
        Assert.True(live.Started);
        Assert.Equal(1, api.FleetCalls);
        await shell.DisposeAsync();
    }

    [Fact]
    public async Task Opening_an_atm_shows_the_detail_and_navigating_away_leaves_its_live_group()
    {
        var (shell, _, live) = Make();
        await shell.StartAsync(default);
        await shell.OpenAtmAsync("A");
        Assert.Same(shell.Detail, shell.Current);
        Assert.Equal(["A"], live.Joined);
        await shell.NavigateAsync(shell.Alerts);
        Assert.Equal(["A"], live.Left);
        Assert.Same(shell.Alerts, shell.Current);
        await shell.DisposeAsync();
    }

    [Fact]
    public async Task Choosing_an_atm_from_the_list_opens_it()
    {
        var (shell, api, live) = Make();
        await shell.StartAsync(default);
        await shell.NavigateAsync(shell.Atms);
        shell.Atms.OpenCommand.Execute(shell.Atms.Items[0]);
        await Task.Delay(50);
        Assert.Same(shell.Detail, shell.Current);
        Assert.Equal(["A"], live.Joined);
        await shell.DisposeAsync();
    }

    [Fact]
    public async Task A_reconnect_reloads_the_current_page_and_the_status_text_follows_the_connection()
    {
        var (shell, api, live) = Make();
        await shell.StartAsync(default);
        var before = api.FleetCalls;
        live.RaiseResync();
        await Task.Delay(50);
        Assert.Equal(before + 1, api.FleetCalls);

        live.RaiseState(LiveState.Reconnecting);
        Assert.Equal("Reconnecting", shell.LiveText);
        live.RaiseState(LiveState.Disconnected);
        Assert.StartsWith("Offline", shell.LiveText);
        live.RaiseState(LiveState.Connected);
        Assert.Equal("Live", shell.LiveText);
        live.HasFleetFeed = false;
        live.RaiseState(LiveState.Connected);
        Assert.Contains("lists refresh", shell.LiveText);
        await shell.DisposeAsync();
    }

    [Fact]
    public async Task Live_alert_changes_reach_the_alerts_page()
    {
        var (shell, api, live) = Make();
        api.Alerts = [FakeApi.Alert()];
        await shell.StartAsync(default);
        await shell.NavigateAsync(shell.Alerts);
        var changed = api.Alerts[0] with { State = "Acknowledged", ETag = "z" };
        live.Raise(changed);
        Assert.Equal("Acknowledged", shell.Alerts.Items[0].State);
        await shell.DisposeAsync();
    }
}
