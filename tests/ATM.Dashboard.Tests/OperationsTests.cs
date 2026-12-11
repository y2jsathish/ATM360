using Atm360.Api.Contracts;
using Atm360.Dashboard.Core.Api;
using Atm360.Dashboard.Core.Auth;
using Atm360.Dashboard.Core.Live;
using Atm360.Dashboard.Core.ViewModels;
using Atm360.OperationsAnalytics;

namespace Atm360.Dashboard.Tests;

public sealed class FakeOps : IOperationsApi
{
    public List<CommandTypeDto> Catalogue { get; set; } =
    [
        new("health.snapshot", "Health snapshot", "Level1", 0, true, []),
        new("services.restart", "Restart a managed service", "Level2", 1, true, ["service"]),
        new("evidence.collect", "Diagnostic bundle", "Level1", 0, false, []),
    ];

    public List<CommandDto> Commands { get; set; } = [];
    public List<SubmitCommandRequest> Submitted { get; } = [];
    public List<Guid> Approved { get; } = [];
    public List<Guid> Canceled { get; } = [];
    public ApiResult<CommandDto>? NextSubmit { get; set; }
    public ApiResult<OperationsAnalyticsReport>? Report { get; set; }
    public List<int> AnalyticsDays { get; } = [];

    public static CommandDto Cmd(string state = "Pending", string by = "olivia", int approvals = 0, int needed = 1, string[]? approvers = null, string terminal = "ATM1") =>
        new(Guid.NewGuid(), Guid.NewGuid(), terminal, "services.restart", "Level2", state, new Dictionary<string, string>(), "r", null, by, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1), DateTimeOffset.UtcNow, needed,
            [.. (approvers ?? []).Take(approvals).Select(a => new ApprovalDto(a, DateTimeOffset.UtcNow, null))], false, 0, null, null);

    public Task<ApiResult<IReadOnlyList<CommandTypeDto>>> GetCatalogueAsync(CancellationToken ct) => Task.FromResult(ApiResult<IReadOnlyList<CommandTypeDto>>.Ok(Catalogue));

    public Task<ApiResult<IReadOnlyList<CommandDto>>> ListCommandsAsync(string? terminalId, string? state, int take, CancellationToken ct) => Task.FromResult(ApiResult<IReadOnlyList<CommandDto>>.Ok(Commands));

    public Task<ApiResult<CommandDto>> SubmitCommandAsync(SubmitCommandRequest request, CancellationToken ct)
    {
        Submitted.Add(request);
        return Task.FromResult(NextSubmit ?? ApiResult<CommandDto>.Ok(Cmd(request.Type == "health.snapshot" ? "Pending" : "Pending", "olivia", 0, request.Type == "health.snapshot" ? 0 : 1, terminal: request.TerminalId)));
    }

    public Task<ApiResult<CommandDto>> ApproveCommandAsync(Guid id, string? comment, CancellationToken ct)
    {
        Approved.Add(id);
        return Task.FromResult(ApiResult<CommandDto>.Ok(Cmd("Accepted", approvals: 1, approvers: ["sam"]) with { Id = id }));
    }

    public Task<ApiResult<CommandDto>> CancelCommandAsync(Guid id, string? reason, CancellationToken ct)
    {
        Canceled.Add(id);
        return Task.FromResult(ApiResult<CommandDto>.Ok(Cmd("Canceled") with { Id = id }));
    }

    public Task<ApiResult<OperationsAnalyticsReport>> GetAnalyticsAsync(int days, CancellationToken ct)
    {
        AnalyticsDays.Add(days);
        return Task.FromResult(Report ?? new ApiResult<OperationsAnalyticsReport>(ApiOutcome.Forbidden));
    }
}

public sealed class FakeBoth(FakeApi api, FakeOps ops) : IDashboardApi, IOperationsApi
{
    public Task<ApiResult<FleetSummaryDto>> GetFleetSummaryAsync(CancellationToken ct) => api.GetFleetSummaryAsync(ct);
    public Task<ApiResult<IReadOnlyList<CashAttentionDto>>> GetCashAttentionAsync(CancellationToken ct) => api.GetCashAttentionAsync(ct);
    public Task<ApiResult<PagedResult<AtmSummaryDto>>> ListAtmsAsync(AtmQuery query, CancellationToken ct) => api.ListAtmsAsync(query, ct);
    public Task<ApiResult<AtmDetailDto>> GetAtmAsync(string terminalId, CancellationToken ct) => api.GetAtmAsync(terminalId, ct);
    public Task<ApiResult<CursorPage<EventDto>>> GetEventsAsync(string terminalId, EventQuery query, CancellationToken ct) => api.GetEventsAsync(terminalId, query, ct);
    public Task<ApiResult<IReadOnlyList<HealthPointDto>>> GetHealthHistoryAsync(string terminalId, DateTimeOffset? from, CancellationToken ct) => api.GetHealthHistoryAsync(terminalId, from, ct);
    public Task<ApiResult<PagedResult<AlertDto>>> ListAlertsAsync(AlertQuery query, CancellationToken ct) => api.ListAlertsAsync(query, ct);
    public Task<ApiResult<AlertDetailDto>> GetAlertAsync(Guid alertId, CancellationToken ct) => api.GetAlertAsync(alertId, ct);
    public Task<ApiResult<AlertDto>> ExecuteAlertCommandAsync(Guid alertId, AlertCommand command, string? etag, string? text, DateTimeOffset? until, CancellationToken ct) => api.ExecuteAlertCommandAsync(alertId, command, etag, text, until, ct);
    public Task<ApiResult<IReadOnlyList<CommandTypeDto>>> GetCatalogueAsync(CancellationToken ct) => ops.GetCatalogueAsync(ct);
    public Task<ApiResult<IReadOnlyList<CommandDto>>> ListCommandsAsync(string? terminalId, string? state, int take, CancellationToken ct) => ops.ListCommandsAsync(terminalId, state, take, ct);
    public Task<ApiResult<CommandDto>> SubmitCommandAsync(SubmitCommandRequest request, CancellationToken ct) => ops.SubmitCommandAsync(request, ct);
    public Task<ApiResult<CommandDto>> ApproveCommandAsync(Guid id, string? comment, CancellationToken ct) => ops.ApproveCommandAsync(id, comment, ct);
    public Task<ApiResult<CommandDto>> CancelCommandAsync(Guid id, string? reason, CancellationToken ct) => ops.CancelCommandAsync(id, reason, ct);
    public Task<ApiResult<OperationsAnalyticsReport>> GetAnalyticsAsync(int days, CancellationToken ct) => ops.GetAnalyticsAsync(days, ct);
}

public sealed class FakeLiveWithFeed(FakeLive inner) : IDashboardLive, ICommandFeed
{
    public LiveState State => inner.State;
    public bool HasFleetFeed => inner.HasFleetFeed;
    public event Action<LiveState>? StateChanged { add => inner.StateChanged += value; remove => inner.StateChanged -= value; }
    public event Action<AlertDto>? AlertChanged { add => inner.AlertChanged += value; remove => inner.AlertChanged -= value; }
    public event Action<IReadOnlyList<EventDto>>? EventsAccepted { add => inner.EventsAccepted += value; remove => inner.EventsAccepted -= value; }
    public event Action<AtmStatusChangedDto>? AtmStatusChanged { add => inner.AtmStatusChanged += value; remove => inner.AtmStatusChanged -= value; }
    public event Action? Resynchronise { add => inner.Resynchronise += value; remove => inner.Resynchronise -= value; }
    public event Action<CommandDto>? CommandChanged;
    public Task StartAsync(CancellationToken ct) => inner.StartAsync(ct);
    public Task JoinAtmAsync(string terminalId, CancellationToken ct) => inner.JoinAtmAsync(terminalId, ct);
    public Task LeaveAtmAsync(string terminalId, CancellationToken ct) => inner.LeaveAtmAsync(terminalId, ct);
    public ValueTask DisposeAsync() => inner.DisposeAsync();
    public void Raise(CommandDto c) => CommandChanged?.Invoke(c);
}

public class OperationsViewModelTests
{
    private static OperationsViewModel Make(FakeOps ops, string role, string name = "olivia") =>
        new(ops, () => new UserInfo(name, new HashSet<string> { role }, false), new InlineDispatcher());

    [Fact]
    public async Task Only_enabled_commands_are_offered_and_the_list_is_newest_first()
    {
        var ops = new FakeOps { Commands = [FakeOps.Cmd() with { CreatedUtc = DateTimeOffset.UtcNow.AddHours(-2) }, FakeOps.Cmd() with { CreatedUtc = DateTimeOffset.UtcNow }] };
        var vm = Make(ops, "Operator");
        await vm.LoadAsync(default);
        Assert.Equal(["health.snapshot", "services.restart"], vm.Catalogue.Select(c => c.Type));
        Assert.True(vm.Commands[0].CreatedUtc > vm.Commands[1].CreatedUtc);
    }

    [Fact]
    public async Task Sending_needs_a_role_a_command_a_terminal_and_a_reason()
    {
        var ops = new FakeOps();
        var viewer = Make(ops, "Viewer");
        await viewer.LoadAsync(default);
        viewer.SelectedType = viewer.Catalogue[0];
        viewer.TerminalId = "ATM1";
        viewer.Reason = "check";
        Assert.False(viewer.CanOperate);
        Assert.False(viewer.SubmitCommand.CanExecute(null));

        var op = Make(ops, "Operator");
        await op.LoadAsync(default);
        Assert.False(op.SubmitCommand.CanExecute(null));
        op.SelectedType = op.Catalogue[0];
        op.TerminalId = "ATM1";
        Assert.False(op.SubmitCommand.CanExecute(null));
        op.Reason = "check";
        Assert.True(op.SubmitCommand.CanExecute(null));
    }

    [Fact]
    public async Task Submit_sends_only_the_catalogue_parameters_with_a_fresh_idempotency_key_and_clears_the_reason()
    {
        var ops = new FakeOps();
        var vm = Make(ops, "Operator");
        await vm.LoadAsync(default);
        vm.SelectedType = vm.Catalogue.Single(c => c.Type == "services.restart");
        Assert.Equal(["service"], vm.Parameters.Select(p => p.Name));
        vm.Parameters[0].Value = " Atm360Worker ";
        vm.TerminalId = " ATM1 ";
        vm.Reason = " worker hung ";
        await vm.SubmitCommand.ExecuteAsync(null);
        var sent = ops.Submitted.Single();
        Assert.Equal(("ATM1", "services.restart", "worker hung"), (sent.TerminalId, sent.Type, sent.Reason));
        Assert.Equal("Atm360Worker", sent.Parameters!["service"]);
        Assert.False(string.IsNullOrEmpty(sent.IdempotencyKey));
        Assert.Contains("waiting for 1 approval", vm.StatusMessage);
        Assert.Equal(string.Empty, vm.Reason);
        Assert.Single(vm.Commands);

        vm.Reason = "again";
        await vm.SubmitCommand.ExecuteAsync(null);
        Assert.NotEqual(ops.Submitted[0].IdempotencyKey, ops.Submitted[1].IdempotencyKey);
    }

    [Fact]
    public async Task A_server_refusal_is_shown_and_nothing_is_added()
    {
        var ops = new FakeOps { NextSubmit = new ApiResult<CommandDto>(ApiOutcome.Forbidden, Message: "That ATM is in a change freeze.") };
        var vm = Make(ops, "Operator");
        await vm.LoadAsync(default);
        vm.SelectedType = vm.Catalogue[0];
        vm.TerminalId = "ATM1";
        vm.Reason = "x";
        await vm.SubmitCommand.ExecuteAsync(null);
        Assert.Equal("That ATM is in a change freeze.", vm.ErrorMessage);
        Assert.Empty(vm.Commands);
    }

    [Fact]
    public async Task The_confirmation_text_says_who_must_approve()
    {
        var vm = Make(new FakeOps(), "Operator");
        await vm.LoadAsync(default);
        vm.SelectedType = vm.Catalogue[0];
        Assert.Contains("only reads", vm.ConfirmationText);
        vm.SelectedType = vm.Catalogue[1];
        Assert.Contains("approval from 1 supervisor", vm.ConfirmationText);
    }

    [Fact]
    public async Task A_person_cannot_approve_their_own_command_or_one_they_already_approved_and_an_operator_cannot_approve()
    {
        var own = FakeOps.Cmd(by: "sam");
        var other = FakeOps.Cmd(by: "olivia");
        var done = FakeOps.Cmd(by: "olivia", approvals: 1, approvers: ["sam"]);
        var ops = new FakeOps { Commands = [own, other, done] };
        var sup = Make(ops, "Supervisor", "sam");
        await sup.LoadAsync(default);
        sup.SelectedCommand = sup.Commands.Single(c => c.Id == own.Id);
        Assert.False(sup.ApproveSelectedCommand.CanExecute(null));
        sup.SelectedCommand = sup.Commands.Single(c => c.Id == done.Id);
        Assert.False(sup.ApproveSelectedCommand.CanExecute(null));
        sup.SelectedCommand = sup.Commands.Single(c => c.Id == other.Id);
        Assert.True(sup.ApproveSelectedCommand.CanExecute(null));
        await sup.ApproveSelectedCommand.ExecuteAsync(null);
        Assert.Equal([other.Id], ops.Approved);
        Assert.Equal("Accepted", sup.Commands.Single(c => c.Id == other.Id).State);

        var op = Make(ops, "Operator", "olivia");
        await op.LoadAsync(default);
        op.SelectedCommand = op.Commands.First(c => c.RequestedBy == "sam");
        Assert.False(op.CanApprove);
        Assert.False(op.ApproveSelectedCommand.CanExecute(null));
    }

    [Fact]
    public async Task Cancel_is_offered_only_for_commands_that_have_not_started()
    {
        var pending = FakeOps.Cmd("Pending");
        var running = FakeOps.Cmd("Executing");
        var ops = new FakeOps { Commands = [pending, running] };
        var vm = Make(ops, "Operator");
        await vm.LoadAsync(default);
        vm.SelectedCommand = vm.Commands.Single(c => c.Id == running.Id);
        Assert.False(vm.CancelSelectedCommand.CanExecute(null));
        vm.SelectedCommand = vm.Commands.Single(c => c.Id == pending.Id);
        Assert.True(vm.CancelSelectedCommand.CanExecute(null));
        await vm.CancelSelectedCommand.ExecuteAsync(null);
        Assert.Equal([pending.Id], ops.Canceled);
        Assert.Equal("Canceled", vm.Commands.Single(c => c.Id == pending.Id).State);
    }

    [Fact]
    public async Task A_live_push_updates_the_row_in_place_adds_new_commands_and_keeps_the_selection()
    {
        var c = FakeOps.Cmd("Pending");
        var vm = Make(new FakeOps { Commands = [c] }, "Operator");
        await vm.LoadAsync(default);
        vm.SelectedCommand = vm.Commands[0];
        vm.OnCommandChanged(c with { State = "Executing" });
        Assert.Single(vm.Commands);
        Assert.Equal("Executing", vm.Commands[0].State);
        Assert.Equal("Executing", vm.SelectedCommand!.State);
        vm.OnCommandChanged(FakeOps.Cmd("Pending", terminal: "ATM9"));
        Assert.Equal(2, vm.Commands.Count);
        Assert.Equal("ATM9", vm.Commands[0].TerminalId);
    }
}

public class AnalyticsViewModelTests
{
    private static OperationsAnalyticsReport Report() => new(DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow, [new("ATM1", 3)], [new("DiskLow", 5)], new AgentStability(1, 2, 2, [new("ATM1", 2)]),
        new DurationResult(4, 90, 60), 12.5, [], new RateResult(8, 10, 80), new RateResult(9, 10, 90), new HealingSummary(4, 3, 0, 1, 0, 75), [new WorkloadItem("alice", 4, 3, 1, 0, null)], []);

    [Fact]
    public async Task The_report_is_shown_as_plain_sentences()
    {
        var ops = new FakeOps { Report = ApiResult<OperationsAnalyticsReport>.Ok(Report()) };
        var vm = new OperationsAnalyticsViewModel(ops);
        await vm.LoadAsync(default);
        Assert.Equal("90 min (median 60, 4 resolved)", vm.MttrText);
        Assert.Equal("12.5 h", vm.MtbfText);
        Assert.Equal("80 % (8 of 10)", vm.CommandSuccessText);
        Assert.Equal("75 % (3 healed, 1 escalated)", vm.AutoHealText);
    }

    [Fact]
    public async Task A_refusal_is_shown_and_changing_the_period_reloads()
    {
        var ops = new FakeOps();
        var vm = new OperationsAnalyticsViewModel(ops);
        await vm.LoadAsync(default);
        Assert.Contains("role does not allow", vm.ErrorMessage);
        ops.Report = ApiResult<OperationsAnalyticsReport>.Ok(Report());
        vm.Days = 90;
        Assert.Equal(90, ops.AnalyticsDays.Last());
        Assert.Null(vm.ErrorMessage);
    }

    [Fact]
    public void Empty_values_read_as_no_data()
    {
        var vm = new OperationsAnalyticsViewModel(new FakeOps());
        Assert.Equal("no data", vm.CommandSuccessText);
        Assert.Equal("no resolved incidents", vm.MttrText);
    }
}

public class ShellOperationsTests
{
    private static string Jwt(string role) => "h." + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($$"""{"preferred_username":"olivia","roles":["{{role}}"]}""")).TrimEnd('=') + ".s";

    [Theory]
    [InlineData("Viewer", new[] { "Fleet", "ATMs", "Alerts", "Cash", "Operations" })]
    [InlineData("Operator", new[] { "Fleet", "ATMs", "Alerts", "Cash", "Operations" })]
    [InlineData("Supervisor", new[] { "Fleet", "ATMs", "Alerts", "Cash", "Operations", "Analytics" })]
    public async Task Navigation_follows_the_role(string role, string[] expected)
    {
        var shell = new ShellViewModel(new FakeBoth(new FakeApi(), new FakeOps()), new FakeLiveWithFeed(new FakeLive()), new StaticTokenProvider(Jwt(role)), new InlineDispatcher(), new DashboardOptions { RefreshSeconds = 3600 }, TimeProvider.System);
        await shell.StartAsync(default);
        Assert.Equal(expected, shell.VisiblePages.Select(p => p.Title));
        await shell.DisposeAsync();
    }

    [Fact]
    public async Task Without_an_operations_api_there_are_no_operations_pages()
    {
        var shell = new ShellViewModel(new FakeApi(), new FakeLive(), new StaticTokenProvider(Jwt("Supervisor")), new InlineDispatcher(), new DashboardOptions { RefreshSeconds = 3600 }, TimeProvider.System);
        await shell.StartAsync(default);
        Assert.Null(shell.Operations);
        Assert.Equal(["Fleet", "ATMs", "Alerts", "Cash"], shell.VisiblePages.Select(p => p.Title));
        await shell.DisposeAsync();
    }

    [Fact]
    public async Task A_live_command_push_reaches_the_operations_page_and_a_role_change_updates_the_buttons()
    {
        var live = new FakeLiveWithFeed(new FakeLive());
        var shell = new ShellViewModel(new FakeBoth(new FakeApi(), new FakeOps()), live, new StaticTokenProvider(Jwt("Operator")), new InlineDispatcher(), new DashboardOptions { RefreshSeconds = 3600 }, TimeProvider.System);
        await shell.StartAsync(default);
        live.Raise(FakeOps.Cmd(terminal: "ATM7"));
        Assert.Equal("ATM7", shell.Operations!.Commands.Single().TerminalId);
        Assert.True(shell.Operations.CanOperate);
        Assert.False(shell.Operations.CanApprove);
        await shell.DisposeAsync();
    }
}
