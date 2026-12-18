using Atm360.RemoteOperations;

namespace Atm360.RemoteOperations.Tests;

public class RebootWorkflowTests
{
    private const string T = "ATM001";

    private sealed class Env
    {
        public FakeTime Time { get; } = new(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));

        public RebootPolicy Policy { get; } = new();

        public RebootHistory History { get; } = new();

        public InMemoryRebootStore Store { get; } = new();

        public RebootWorkflow Flow() => new(Store, History, Policy, Time);
    }

    private static RebootFacts Good(string? boot = "boot-A") => new(true, true, true, true, true, "alice", ["bob", "carol"], boot);

    private static AgentReturn Back(string boot, bool windows = true) => new(boot, windows, DateTimeOffset.UnixEpoch);

    private static RebootRecord ToShutdown(Env e, Guid id)
    {
        var f = e.Flow();
        Assert.Equal(RebootState.PreflightPassed, f.Request(id, T, Good()).State);
        f.AgentAcknowledged(id);
        return f.ShutdownIssued(id);
    }

    [Fact]
    public void The_full_path_completes_only_with_a_new_boot_id_and_every_check()
    {
        var e = new Env();
        var id = Guid.NewGuid();
        Assert.Equal(RebootState.ShutdownIssued, ToShutdown(e, id).State);
        var f = e.Flow();
        Assert.Equal(RebootState.AgentLost, f.AgentDisconnected(id).State);
        e.Time.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(RebootState.BootVerified, f.AgentReconnected(id, Back("boot-B")).State);
        Assert.Equal(RebootState.ServicesVerified, f.ServicesVerified(id, true, true).State);
        Assert.Equal(RebootState.MonitoringRecovered, f.MonitoringRecovered(id, true).State);
        var done = f.Complete(id);
        Assert.Equal(RebootState.Completed, done.State);
        Assert.Equal("boot-B", done.BootIdAfter);
    }

    [Fact]
    public void Disconnection_alone_is_never_success_and_the_same_boot_id_proves_nothing()
    {
        var e = new Env();
        var id = Guid.NewGuid();
        ToShutdown(e, id);
        var f = e.Flow();
        f.AgentDisconnected(id);
        var same = f.AgentReconnected(id, Back("boot-A"));   // the agent came back, but the machine did not restart
        Assert.Equal(RebootState.AgentLost, same.State);
        Assert.Contains(same.Steps, s => s.Detail != null && s.Detail.Contains("no restart proven"));
        Assert.Equal(RebootState.AgentLost, f.Complete(id).State);
        Assert.Equal(RebootState.AgentLost, f.ServicesVerified(id, true, true).State);   // cannot skip ahead
    }

    [Fact]
    public void A_timeout_fails_the_request_and_blocks_the_next_reboot_until_cleared()
    {
        var e = new Env();
        var id = Guid.NewGuid();
        ToShutdown(e, id);
        var f = e.Flow();
        f.AgentDisconnected(id);
        Assert.Equal(RebootState.AgentLost, f.CheckTimeout(id).State);   // not yet
        e.Time.Advance(TimeSpan.FromMinutes(21));
        Assert.Equal(RebootState.TimedOut, f.CheckTimeout(id).State);

        e.Time.Advance(TimeSpan.FromDays(2));   // outside the 24 hour window, but the failure still blocks
        var blocked = f.Request(Guid.NewGuid(), T, Good("boot-C"));
        Assert.Equal(RebootState.Rejected, blocked.State);
        Assert.Contains("failed or timed out", blocked.Steps.Last().Detail);

        e.History.ClearBlock(T, e.Time.GetUtcNow());
        Assert.Equal(RebootState.PreflightPassed, f.Request(Guid.NewGuid(), T, Good("boot-C")).State);
    }

    [Fact]
    public void A_failed_service_check_ends_the_request_as_failed()
    {
        var e = new Env();
        var id = Guid.NewGuid();
        ToShutdown(e, id);
        var f = e.Flow();
        f.AgentReconnected(id, Back("boot-B"));
        Assert.Equal(RebootState.Failed, f.ServicesVerified(id, true, false).State);
        Assert.Equal(RebootState.Failed, f.Complete(id).State);
    }

    [Fact]
    public void Windows_not_running_after_the_return_waits_in_AgentReturned()
    {
        var e = new Env();
        var id = Guid.NewGuid();
        ToShutdown(e, id);
        Assert.Equal(RebootState.AgentReturned, e.Flow().AgentReconnected(id, Back("boot-B", windows: false)).State);
    }

    [Fact]
    public void The_request_survives_a_restart_of_the_server_process()
    {
        var e = new Env();
        var id = Guid.NewGuid();
        ToShutdown(e, id);
        e.Flow().AgentDisconnected(id);
        var afterRestart = new RebootWorkflow(e.Store, e.History, e.Policy, e.Time);   // new workflow object, same store
        Assert.Equal(RebootState.BootVerified, afterRestart.AgentReconnected(id, Back("boot-B")).State);
    }

    [Fact]
    public void A_second_reboot_inside_the_window_is_refused_even_after_success()
    {
        var e = new Env();
        var id = Guid.NewGuid();
        ToShutdown(e, id);
        var f = e.Flow();
        f.AgentReconnected(id, Back("boot-B"));
        f.ServicesVerified(id, true, true);
        f.MonitoringRecovered(id, true);
        f.Complete(id);
        e.Time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(RebootState.Rejected, f.Request(Guid.NewGuid(), T, Good("boot-B")).State);
        e.Time.Advance(TimeSpan.FromHours(23));
        Assert.Equal(RebootState.PreflightPassed, f.Request(Guid.NewGuid(), T, Good("boot-B")).State);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Any_unknown_or_unsafe_precondition_rejects_the_request(int which)
    {
        var f = Good();
        f = which switch
        {
            0 => f with { IdentityVerified = null },
            1 => f with { MaintenanceAuthorized = false },
            2 => f with { NoActiveTransactions = null },
            3 => f with { AtmOutOfService = false },
            _ => f with { NoPendingOperations = null },
        };
        var e = new Env();
        var r = e.Flow().Request(Guid.NewGuid(), T, f);
        Assert.Equal(RebootState.Rejected, r.State);
        Assert.Empty(e.History.Violations("OTHER", e.Policy, e.Time.GetUtcNow()));
    }

    [Fact]
    public void The_requester_cannot_be_one_of_the_two_approvers_and_the_boot_id_must_be_known()
    {
        var e = new Env();
        Assert.Equal(RebootState.Rejected, e.Flow().Request(Guid.NewGuid(), T, Good() with { Approvers = ["alice", "bob"] }).State);
        Assert.Equal(RebootState.Rejected, e.Flow().Request(Guid.NewGuid(), T, Good() with { Approvers = ["bob", "BOB"] }).State);
        Assert.Equal(RebootState.Rejected, e.Flow().Request(Guid.NewGuid(), T, Good(boot: null)).State);
    }

    [Fact]
    public void A_rejected_request_does_not_use_up_the_reboot_allowance()
    {
        var e = new Env();
        e.Flow().Request(Guid.NewGuid(), T, Good() with { AtmOutOfService = false });
        Assert.Equal(RebootState.PreflightPassed, e.Flow().Request(Guid.NewGuid(), T, Good()).State);
    }

    [Fact]
    public void The_operating_system_command_is_fixed_and_carries_no_operator_text()
    {
        var (exe, args) = RebootCommand.Build("C:\\Windows\\System32", Guid.Parse("11111111-2222-3333-4444-555555555555"));
        Assert.EndsWith("shutdown.exe", exe);
        Assert.Equal(["/r", "/t", "30", "/c"], args.Take(4));
        Assert.Equal("ATM360 approved maintenance restart 11111111222233334444555555555555", args[4]);
    }
}
