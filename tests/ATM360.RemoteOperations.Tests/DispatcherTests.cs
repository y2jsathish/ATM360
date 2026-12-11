using Atm360.RemoteOperations;
using static Atm360.RemoteOperations.Tests.Rig;

namespace Atm360.RemoteOperations.Tests;

public class SubmitTests
{
    [Fact]
    public async Task Everything_is_off_by_default()
    {
        var o = new RemoteOperationsOptions();
        Assert.False(o.Enabled);
        Assert.Empty(o.EnabledCommandTypes);
        Assert.False(o.EmergencyOverrideEnabled);
        var rig = new Rig();
        rig.Options.Enabled = false;
        var r = await rig.Dispatcher.SubmitAsync(Req("logs.collect", p: ("source", "Xfs")), Alice, default);
        Assert.Equal(DispatchOutcome.Disabled, r.Outcome);
    }

    [Fact]
    public async Task A_type_not_listed_for_the_site_is_refused_even_though_the_catalogue_has_it()
    {
        var rig = new Rig();
        rig.Options.EnabledCommandTypes.Clear();
        var r = await rig.Dispatcher.SubmitAsync(Req("health.snapshot"), Alice, default);
        Assert.Equal(DispatchOutcome.Invalid, r.Outcome);
    }

    [Theory]
    [InlineData("registry.edit")]
    [InlineData("powershell.run")]
    [InlineData("files.delete")]
    [InlineData("")]
    public async Task An_unknown_command_is_refused_the_allow_list_is_not_a_deny_list(string type)
    {
        var rig = new Rig();
        var r = await rig.Dispatcher.SubmitAsync(Req(type), Root, default);
        Assert.Equal(DispatchOutcome.Invalid, r.Outcome);
        Assert.Empty(await rig.Store.ListOpenAsync(default));
    }

    [Theory]
    [InlineData("cash.dispense")]
    [InlineData("WFS_CMD_CDM_RETRACT")]
    [InlineData("card.eject")]
    [InlineData("pin.verify")]
    [InlineData("epp.loadkey")]
    [InlineData("balance.inquiry")]
    [InlineData("transaction.start")]
    [InlineData("host.financial.send")]
    [InlineData("account.transfer")]
    public async Task A_prohibited_command_is_blocked_audited_and_never_stored_even_for_an_administrator(string type)
    {
        var rig = new Rig();
        rig.Options.EnabledCommandTypes.Add(type);   // even an operator who somehow enabled it cannot
        var r = await rig.Dispatcher.SubmitAsync(Req(type), Root, default);
        Assert.Equal(DispatchOutcome.Prohibited, r.Outcome);
        Assert.Empty(await rig.Store.ListOpenAsync(default));
        var rows = await rig.Sink.ReadAllAsync(default);
        var row = Assert.Single(rows);
        Assert.Equal("ProhibitedCommandBlocked", row.Entry.Action);
        Assert.Equal("root", row.Entry.Actor);
    }

    [Fact]
    public async Task A_prohibited_word_hidden_in_a_parameter_is_blocked()
    {
        var rig = new Rig();
        var r = await rig.Dispatcher.SubmitAsync(Req("services.restart", p: ("service", "Dispense")), Root, default);
        Assert.Equal(DispatchOutcome.Prohibited, r.Outcome);
    }

    [Fact]
    public async Task Undeclared_and_out_of_range_parameters_are_refused()
    {
        var rig = new Rig();
        Assert.Equal(DispatchOutcome.Invalid, (await rig.Dispatcher.SubmitAsync(Req("logs.collect", p: ("source", "Xfs")).WithParam("path", "C:\\Windows"), Alice, default)).Outcome);
        Assert.Equal(DispatchOutcome.Invalid, (await rig.Dispatcher.SubmitAsync(Req("logs.collect", p: ("source", "../../etc")), Alice, default)).Outcome);
        Assert.Equal(DispatchOutcome.Invalid, (await rig.Dispatcher.SubmitAsync(Req("logs.collect", p: ("source", "Xfs")).WithParam("sinceMinutes", "999999"), Alice, default)).Outcome);
        Assert.Equal(DispatchOutcome.Invalid, (await rig.Dispatcher.SubmitAsync(Req("services.restart", p: ("service", "SomeOtherService")), Alice, default)).Outcome);
        Assert.Equal(DispatchOutcome.Invalid, (await rig.Dispatcher.SubmitAsync(Req("services.restart"), Alice, default)).Outcome);
    }

    [Fact]
    public async Task Roles_and_scope_decide_who_can_send_what()
    {
        var rig = new Rig();
        var viewer = Op("v", OpsRoles.Viewer);
        Assert.Equal(DispatchOutcome.Forbidden, (await rig.Dispatcher.SubmitAsync(Req("health.snapshot"), viewer, default)).Outcome);
        Assert.Equal(DispatchOutcome.Forbidden, (await rig.Dispatcher.SubmitAsync(Req("atmapp.restart"), Alice, default)).Outcome);   // Level 3 needs a Supervisor
        var abuDhabiOnly = Op("ad", OpsRoles.Operator, all: false, regions: ["AbuDhabi"]);
        Assert.Equal(DispatchOutcome.Forbidden, (await rig.Dispatcher.SubmitAsync(Req("health.snapshot", "ATM001"), abuDhabiOnly, default)).Outcome);
        Assert.Equal(DispatchOutcome.Created, (await rig.Dispatcher.SubmitAsync(Req("health.snapshot", "ATM002"), abuDhabiOnly, default)).Outcome);
        var nobody = Op("n", OpsRoles.Operator, all: false);
        Assert.Equal(DispatchOutcome.Forbidden, (await rig.Dispatcher.SubmitAsync(Req("health.snapshot"), nobody, default)).Outcome);
        var ncrOnly = Op("ncr", OpsRoles.Operator, all: false, vendors: [VendorFamily.Ncr]);
        Assert.Equal(DispatchOutcome.Forbidden, (await rig.Dispatcher.SubmitAsync(Req("health.snapshot", "ATM002"), ncrOnly, default)).Outcome);
    }

    [Fact]
    public async Task An_unknown_atm_and_a_change_freeze_are_refused()
    {
        var rig = new Rig();
        Assert.Equal(DispatchOutcome.Invalid, (await rig.Dispatcher.SubmitAsync(Req("health.snapshot", "NOPE"), Alice, default)).Outcome);
        Assert.Equal(DispatchOutcome.Invalid, (await rig.Dispatcher.SubmitAsync(Req("services.restart", "FROZEN", null, ("service", "Atm360Agent")), Alice, default)).Outcome);
        Assert.Equal(DispatchOutcome.Created, (await rig.Dispatcher.SubmitAsync(Req("health.snapshot", "FROZEN"), Alice, default)).Outcome);   // read-only work is allowed in a freeze
    }

    [Fact]
    public async Task The_same_idempotency_key_returns_the_same_command_and_a_different_request_conflicts()
    {
        var rig = new Rig();
        var a = await rig.Dispatcher.SubmitAsync(Req("health.snapshot", key: "k1"), Alice, default);
        var b = await rig.Dispatcher.SubmitAsync(Req("health.snapshot", key: "k1"), Alice, default);
        Assert.Equal(DispatchOutcome.Created, a.Outcome);
        Assert.Equal(DispatchOutcome.Duplicate, b.Outcome);
        Assert.Equal(a.Command!.Id, b.Command!.Id);
        var c = await rig.Dispatcher.SubmitAsync(Req("logs.collect", key: "k1", p: ("source", "Xfs")), Alice, default);
        Assert.Equal(DispatchOutcome.Conflict, c.Outcome);
        Assert.Single(await rig.Store.ListOpenAsync(default));
    }

    [Fact]
    public async Task One_atm_cannot_collect_an_unbounded_queue()
    {
        var rig = new Rig();
        rig.Options.MaxOpenCommandsPerAtm = 2;
        await rig.Submit("health.snapshot");
        await rig.Submit("health.snapshot");
        Assert.Equal(DispatchOutcome.Limited, (await rig.Dispatcher.SubmitAsync(Req("health.snapshot"), Alice, default)).Outcome);
    }

    [Fact]
    public void Options_cannot_lower_the_approval_floor()
    {
        var o = new RemoteOperationsOptions { Level2Approvals = 0, Level3Approvals = 1 };
        Assert.Equal(2, o.Validate().Count);
        Assert.Equal(1, o.ApprovalsFor(RiskLevel.Level2));
        Assert.Equal(2, o.ApprovalsFor(RiskLevel.Level3));
        Assert.Equal(0, o.ApprovalsFor(RiskLevel.Level1));
        Assert.Empty(new RemoteOperationsOptions().Validate());
    }
}

public class ApprovalTests
{
    private static readonly (string, string) Svc = ("service", "Atm360Agent");

    [Fact]
    public async Task Level_1_needs_no_approval_level_2_needs_one_level_3_needs_two()
    {
        var rig = new Rig();
        Assert.Equal(0, (await rig.Submit("health.snapshot")).ApprovalsRequired);
        Assert.Equal(1, (await rig.Submit("services.restart", Alice, Svc)).ApprovalsRequired);
        Assert.Equal(2, (await rig.Submit("middleware.restart", Bob)).ApprovalsRequired);
    }

    [Fact]
    public async Task Nobody_approves_their_own_command_and_nobody_approves_twice()
    {
        var rig = new Rig();
        var cmd = await rig.Submit("middleware.restart", Bob);
        Assert.Equal(DispatchOutcome.Forbidden, (await rig.Dispatcher.ApproveAsync(cmd.Id, Bob, null, default)).Outcome);
        Assert.Equal(DispatchOutcome.Updated, (await rig.Dispatcher.ApproveAsync(cmd.Id, Carol, null, default)).Outcome);
        Assert.Equal(DispatchOutcome.Forbidden, (await rig.Dispatcher.ApproveAsync(cmd.Id, Carol, null, default)).Outcome);
        var final = await rig.Store.GetAsync(cmd.Id, default);
        Assert.False(final!.ApprovalsSatisfied);
        Assert.Equal(DispatchOutcome.Updated, (await rig.Dispatcher.ApproveAsync(cmd.Id, Root, null, default)).Outcome);
        Assert.True((await rig.Store.GetAsync(cmd.Id, default))!.ApprovalsSatisfied);
    }

    [Fact]
    public async Task An_operator_cannot_approve_and_an_approver_must_be_in_scope()
    {
        var rig = new Rig();
        var cmd = await rig.Submit("services.restart", Alice, Svc);
        Assert.Equal(DispatchOutcome.Forbidden, (await rig.Dispatcher.ApproveAsync(cmd.Id, Op("op2", OpsRoles.Operator), null, default)).Outcome);
        var wrongRegion = Op("sup", OpsRoles.Supervisor, all: false, regions: ["AbuDhabi"]);
        Assert.Equal(DispatchOutcome.NotFound, (await rig.Dispatcher.ApproveAsync(cmd.Id, wrongRegion, null, default)).Outcome);
    }

    [Fact]
    public async Task An_unapproved_command_is_never_delivered_and_an_approved_one_is()
    {
        var rig = new Rig();
        var cmd = await rig.Submit("services.restart", Alice, Svc);
        Assert.Null(await rig.Gateway.LeaseNextAsync("ATM001", default));
        await rig.Dispatcher.ApproveAsync(cmd.Id, Bob, null, default);
        var env = await rig.Gateway.LeaseNextAsync("ATM001", default);
        Assert.NotNull(env);
        Assert.Equal(["bob"], env!.Envelope.Approvers);
    }

    [Fact]
    public async Task An_approval_expires_so_it_cannot_be_used_later()
    {
        var rig = new Rig();
        var cmd = await rig.Submit("middleware.restart", Bob);
        await rig.Dispatcher.ApproveAsync(cmd.Id, Carol, null, default);
        rig.Time.Advance(rig.Options.ApprovalValidity + TimeSpan.FromMinutes(1));
        await rig.Dispatcher.ApproveAsync(cmd.Id, Root, null, default);   // second approval is fresh, the first is stale
        Assert.Null(await rig.Gateway.LeaseNextAsync("ATM001", default));
    }

    [Fact]
    public async Task Emergency_override_is_off_by_default_and_needs_an_administrator_a_reason_and_a_different_person()
    {
        var rig = new Rig();
        var cmd = await rig.Submit("middleware.restart", Bob);
        const string reason = "Branch down, customers affected, approvers unreachable";
        Assert.Equal(DispatchOutcome.Forbidden, (await rig.Dispatcher.EmergencyOverrideAsync(cmd.Id, Root, reason, default)).Outcome);
        rig.Options.EmergencyOverrideEnabled = true;
        Assert.Equal(DispatchOutcome.Forbidden, (await rig.Dispatcher.EmergencyOverrideAsync(cmd.Id, Carol, reason, default)).Outcome);   // not an Administrator
        Assert.Equal(DispatchOutcome.Forbidden, (await rig.Dispatcher.EmergencyOverrideAsync(cmd.Id, Root, "too short", default)).Outcome);
        var own = await rig.Submit("middleware.restart", Op("root", OpsRoles.Administrator));
        Assert.Equal(DispatchOutcome.Forbidden, (await rig.Dispatcher.EmergencyOverrideAsync(own.Id, Root, reason, default)).Outcome);
        Assert.Equal(DispatchOutcome.Updated, (await rig.Dispatcher.EmergencyOverrideAsync(cmd.Id, Root, reason, default)).Outcome);
        var env = await rig.Gateway.LeaseNextAsync("ATM001", default);
        Assert.True(env!.Envelope.EmergencyOverride);
        var audit = await rig.Sink.ReadAllAsync(default);
        Assert.Contains(audit, r => r.Entry.Action == "EmergencyOverride" && r.Entry.Actor == "root");
    }

    [Fact]
    public async Task Emergency_override_cannot_release_a_prohibited_command()
    {
        var rig = new Rig();
        rig.Options.EmergencyOverrideEnabled = true;
        var cmd = await rig.Submit("middleware.restart", Bob);
        // Simulate a tampered store: the stored command is changed to a prohibited type behind the dispatcher's back.
        var tampered = cmd with { Type = "cash.dispense" };
        Assert.True(await rig.Store.TryUpdateAsync(tampered, cmd.Version, default));
        var r = await rig.Dispatcher.EmergencyOverrideAsync(cmd.Id, Root, "Emergency, branch is down and nobody can approve", default);
        Assert.Equal(DispatchOutcome.Forbidden, r.Outcome);
        Assert.False((await rig.Store.GetAsync(cmd.Id, default))!.EmergencyOverride);
    }

    [Fact]
    public async Task A_tampered_stored_command_is_refused_at_signing_and_audited()
    {
        var rig = new Rig();
        var cmd = await rig.Submit("health.snapshot");
        Assert.True(await rig.Store.TryUpdateAsync(cmd with { Type = "card.eject" }, cmd.Version, default));
        Assert.Null(await rig.Gateway.LeaseNextAsync("ATM001", default));
        var stored = await rig.Store.GetAsync(cmd.Id, default);
        Assert.Equal(CommandState.Failed, stored!.State);
        Assert.Contains(await rig.Sink.ReadAllAsync(default), r => r.Entry.Action == "ProhibitedCommandBlocked" && r.Entry.ActorType == "System");
    }

    [Fact]
    public async Task Cancel_is_for_the_requester_or_a_supervisor_and_only_before_execution()
    {
        var rig = new Rig();
        var cmd = await rig.Submit("health.snapshot");
        Assert.Equal(DispatchOutcome.Forbidden, (await rig.Dispatcher.CancelAsync(cmd.Id, Op("other", OpsRoles.Operator), null, default)).Outcome);
        Assert.Equal(DispatchOutcome.Updated, (await rig.Dispatcher.CancelAsync(cmd.Id, Alice, "no longer needed", default)).Outcome);
        Assert.Equal(CommandState.Canceled, (await rig.Store.GetAsync(cmd.Id, default))!.State);
        Assert.Equal(DispatchOutcome.Conflict, (await rig.Dispatcher.CancelAsync(cmd.Id, Alice, null, default)).Outcome);
        Assert.Null(await rig.Gateway.LeaseNextAsync("ATM001", default));
    }
}

internal static class RequestExtensions
{
    public static CommandRequest WithParam(this CommandRequest r, string k, string v) =>
        r with { Parameters = new Dictionary<string, string>(r.Parameters) { [k] = v } };
}
