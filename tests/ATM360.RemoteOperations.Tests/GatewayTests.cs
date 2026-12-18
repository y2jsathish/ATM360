using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Atm360.RemoteOperations;
using static Atm360.RemoteOperations.Tests.Rig;

namespace Atm360.RemoteOperations.Tests;

public class GatewayTests
{
    [Fact]
    public async Task Delivery_is_leased_retried_with_back_off_and_gives_up()
    {
        var rig = new Rig();
        rig.Options.MaxDeliveryAttempts = 3;
        rig.Options.LeaseDuration = TimeSpan.FromSeconds(5);
        var cmd = await rig.Submit("health.snapshot");
        var first = await rig.Gateway.LeaseNextAsync("ATM001", default);
        Assert.Equal(1, first!.Envelope.Attempt);
        Assert.Null(await rig.Gateway.LeaseNextAsync("ATM001", default));   // leased, not handed out twice
        rig.Time.Advance(rig.Options.LeaseDuration + TimeSpan.FromSeconds(1));
        Assert.Null(await rig.Gateway.LeaseNextAsync("ATM001", default));   // lease over but still backing off (15 s base)
        rig.Time.Advance(rig.Options.RetryBaseDelay);
        Assert.Equal(2, (await rig.Gateway.LeaseNextAsync("ATM001", default))!.Envelope.Attempt);
        rig.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(3, (await rig.Gateway.LeaseNextAsync("ATM001", default))!.Envelope.Attempt);
        rig.Time.Advance(TimeSpan.FromMinutes(10));
        Assert.Null(await rig.Gateway.LeaseNextAsync("ATM001", default));
        Assert.Equal(1, await rig.Gateway.SweepAsync(default));
        Assert.Equal(CommandState.Failed, (await rig.Store.GetAsync(cmd.Id, default))!.State);
    }

    [Fact]
    public void Back_off_doubles_and_is_capped()
    {
        var b = TimeSpan.FromSeconds(10);
        var cap = TimeSpan.FromMinutes(1);
        Assert.Equal(TimeSpan.FromSeconds(10), RetryPolicy.Delay(1, b, cap));
        Assert.Equal(TimeSpan.FromSeconds(20), RetryPolicy.Delay(2, b, cap));
        Assert.Equal(TimeSpan.FromSeconds(40), RetryPolicy.Delay(3, b, cap));
        Assert.Equal(cap, RetryPolicy.Delay(4, b, cap));
        Assert.Equal(cap, RetryPolicy.Delay(50, b, cap));
        Assert.True(RetryPolicy.Delay(3, b, cap, 1.0) < RetryPolicy.Delay(3, b, cap, 0));
    }

    [Fact]
    public async Task The_agent_walks_a_command_through_the_states_and_a_repeated_report_is_harmless()
    {
        var rig = new Rig();
        var cmd = await rig.Submit("health.snapshot");
        await rig.Gateway.LeaseNextAsync("ATM001", default);
        Assert.True((await rig.Gateway.AcceptAsync(cmd.Id, "ATM001", default)).Ok);
        Assert.True((await rig.Gateway.AcceptAsync(cmd.Id, "ATM001", default)).Ok);
        Assert.True((await rig.Gateway.StartAsync(cmd.Id, "ATM001", default)).Ok);
        Assert.True((await rig.Gateway.CompleteAsync(cmd.Id, "ATM001", true, "ok", null, default)).Ok);
        Assert.Equal(CommandState.Completed, (await rig.Store.GetAsync(cmd.Id, default))!.State);
        Assert.Equal(GatewayOutcome.Conflict, (await rig.Gateway.CompleteAsync(cmd.Id, "ATM001", false, null, "late", default)).Outcome);
        Assert.Null(await rig.Gateway.LeaseNextAsync("ATM001", default));
    }

    [Fact]
    public async Task One_terminal_cannot_report_on_another_terminals_command()
    {
        var rig = new Rig();
        var cmd = await rig.Submit("health.snapshot");
        await rig.Gateway.LeaseNextAsync("ATM001", default);
        Assert.Equal(GatewayOutcome.NotFound, (await rig.Gateway.AcceptAsync(cmd.Id, "ATM002", default)).Outcome);
        Assert.Null(await rig.Gateway.LeaseNextAsync("ATM002", default));
    }

    [Fact]
    public async Task Skipping_a_state_is_refused()
    {
        var rig = new Rig();
        var cmd = await rig.Submit("health.snapshot");
        await rig.Gateway.LeaseNextAsync("ATM001", default);
        Assert.Equal(GatewayOutcome.Conflict, (await rig.Gateway.CompleteAsync(cmd.Id, "ATM001", true, null, null, default)).Outcome);
    }

    [Fact]
    public async Task Waiting_and_running_commands_time_out()
    {
        var rig = new Rig();
        var waiting = await rig.Submit("health.snapshot");
        rig.Time.Advance(rig.Options.QueueTimeToLive + TimeSpan.FromSeconds(1));
        Assert.Equal(1, await rig.Gateway.SweepAsync(default));
        Assert.Equal(CommandState.TimedOut, (await rig.Store.GetAsync(waiting.Id, default))!.State);
        Assert.Null(await rig.Gateway.LeaseNextAsync("ATM001", default));

        var running = await rig.Submit("health.snapshot");
        await rig.Gateway.LeaseNextAsync("ATM001", default);
        await rig.Gateway.AcceptAsync(running.Id, "ATM001", default);
        await rig.Gateway.StartAsync(running.Id, "ATM001", default);
        rig.Time.Advance(TimeSpan.FromMinutes(3));
        await rig.Gateway.SweepAsync(default);
        Assert.Equal(CommandState.TimedOut, (await rig.Store.GetAsync(running.Id, default))!.State);
    }

    [Fact]
    public async Task Nothing_is_delivered_when_the_platform_is_switched_off_again()
    {
        var rig = new Rig();
        await rig.Submit("health.snapshot");
        rig.Options.Enabled = false;
        Assert.Null(await rig.Gateway.LeaseNextAsync("ATM001", default));
    }

    [Fact]
    public async Task The_whole_path_works_end_to_end_with_a_real_signature_and_an_agent_executor()
    {
        var rig = new Rig();
        var handler = new EchoHandler("services.restart");
        var exec = new AgentCommandExecutor("ATM001", rig.Catalogue, new CommandHandlerRegistry(rig.Catalogue, [handler]), SigningKeyRing.ForAgent([("k1", rig.GatewayKey)]), rig.Time);
        var cmd = await rig.Submit("services.restart", Alice, ("service", "Atm360Agent"));
        await rig.Dispatcher.ApproveAsync(cmd.Id, Bob, "ok", default);
        var env = await rig.Gateway.LeaseNextAsync("ATM001", default);
        var result = await exec.ExecuteAsync(env!, default);
        Assert.Equal(ExecutionStatus.Completed, result.Status);
        Assert.Equal(1, handler.Calls);
    }
}

public class AgentExecutorTests
{
    private static (AgentCommandExecutor Exec, Rig Rig, EchoHandler Handler) Make(Func<int, HandlerResult>? behaviour = null, string type = "services.restart")
    {
        var rig = new Rig();
        var h = new EchoHandler(type, behaviour);
        var exec = new AgentCommandExecutor("ATM001", rig.Catalogue, new CommandHandlerRegistry(rig.Catalogue, [h]), SigningKeyRing.ForAgent([("k1", rig.GatewayKey)]), rig.Time);
        return (exec, rig, h);
    }

    private static CommandEnvelope Env(Rig rig, string type = "services.restart", string terminal = "ATM001", IReadOnlyDictionary<string, string>? p = null, string[]? approvers = null, RiskLevel level = RiskLevel.Level2, bool emergency = false) =>
        new(Guid.NewGuid(), Guid.NewGuid(), terminal, type, level, p ?? new Dictionary<string, string> { ["service"] = "Atm360Agent" }, rig.Time.GetUtcNow(), rig.Time.GetUtcNow().AddMinutes(5), "alice", approvers ?? ["bob"], emergency, 1);

    [Fact]
    public async Task A_correctly_signed_prohibited_command_is_still_refused_by_the_agent()
    {
        var (exec, rig, _) = Make();
        foreach (var t in new[] { "cash.dispense", "card.eject", "pin.verify", "balance.inquiry", "epp.loadkey" })
        {
            var signed = rig.GatewayKeys.Sign(Env(rig, t, p: new Dictionary<string, string>(), approvers: ["bob", "carol"], level: RiskLevel.Level3));
            var r = await exec.ExecuteAsync(signed, default);
            Assert.Equal(ExecutionStatus.Rejected, r.Status);
            Assert.Contains("Prohibited", r.Error);
        }
    }

    [Fact]
    public async Task A_correctly_signed_unknown_command_is_refused_and_a_handler_for_it_cannot_exist()
    {
        var (exec, rig, _) = Make();
        var r = await exec.ExecuteAsync(rig.GatewayKeys.Sign(Env(rig, "registry.edit", p: new Dictionary<string, string>())), default);
        Assert.Equal(ExecutionStatus.Rejected, r.Status);
        Assert.Contains("Unknown", r.Error);
    }

    [Fact]
    public async Task A_prohibited_parameter_inside_an_otherwise_valid_signed_command_is_refused()
    {
        var (exec, rig, _) = Make();
        var r = await exec.ExecuteAsync(rig.GatewayKeys.Sign(Env(rig, p: new Dictionary<string, string> { ["service"] = "Atm360Agent", ["action"] = "dispense" })), default);
        Assert.Equal(ExecutionStatus.Rejected, r.Status);
    }

    [Fact]
    public async Task A_tampered_forged_wrong_terminal_and_expired_envelopes_are_refused()
    {
        var (exec, rig, handler) = Make();
        var good = rig.GatewayKeys.Sign(Env(rig));
        var tampered = good with { Envelope = good.Envelope with { Parameters = new Dictionary<string, string> { ["service"] = "XfsManager" } } };
        Assert.Contains("BadSignature", (await exec.ExecuteAsync(tampered, default)).Error);

        using var attacker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var forged = SigningKeyRing.ForGateway("k1", attacker).Sign(Env(rig));
        Assert.Contains("BadSignature", (await exec.ExecuteAsync(forged, default)).Error);

        var other = rig.GatewayKeys.Sign(Env(rig, terminal: "ATM002"));
        Assert.Contains("WrongTerminal", (await exec.ExecuteAsync(other, default)).Error);

        var unknownKey = SigningKeyRing.ForGateway("k9", rig.GatewayKey).Sign(Env(rig));
        Assert.Contains("UnknownKey", (await exec.ExecuteAsync(unknownKey, default)).Error);

        var old = rig.GatewayKeys.Sign(Env(rig));
        rig.Time.Advance(TimeSpan.FromMinutes(30));
        Assert.Contains("Expired", (await exec.ExecuteAsync(old, default)).Error);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task The_agent_does_not_trust_the_gateway_about_approvals()
    {
        var (exec, rig, handler) = Make();
        var none = rig.GatewayKeys.Sign(Env(rig, approvers: []));
        Assert.Contains("approvals", (await exec.ExecuteAsync(none, default)).Error);
        var selfApproved = rig.GatewayKeys.Sign(Env(rig, approvers: ["alice"]));   // alice is the requester
        Assert.Equal(ExecutionStatus.Rejected, (await exec.ExecuteAsync(selfApproved, default)).Status);
        var level3 = rig.GatewayKeys.Sign(Env(rig, "services.restart", approvers: ["bob"], level: RiskLevel.Level3));
        Assert.Contains("risk level", (await exec.ExecuteAsync(level3, default)).Error);   // level must match the catalogue
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task A_replayed_command_runs_once()
    {
        var (exec, rig, handler) = Make();
        var signed = rig.GatewayKeys.Sign(Env(rig));
        Assert.Equal(ExecutionStatus.Completed, (await exec.ExecuteAsync(signed, default)).Status);
        Assert.Equal(ExecutionStatus.Rejected, (await exec.ExecuteAsync(signed, default)).Status);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task A_replayed_command_is_refused_after_the_agent_process_restarts()
    {
        var rig = new Rig();
        var dir = Directory.CreateTempSubdirectory("atm360-replay-").FullName;
        try
        {
            var path = Path.Combine(dir, "replay.log");
            var signed = rig.GatewayKeys.Sign(Env(rig));
            var h1 = new EchoHandler("services.restart");
            using (var store1 = new FileReplayStore(path, rig.Time))
            {
                var e1 = new AgentCommandExecutor("ATM001", rig.Catalogue, new CommandHandlerRegistry(rig.Catalogue, [h1]), SigningKeyRing.ForAgent([("k1", rig.GatewayKey)]), rig.Time, replay: store1);
                Assert.Equal(ExecutionStatus.Completed, (await e1.ExecuteAsync(signed, default)).Status);
            }

            var h2 = new EchoHandler("services.restart");
            using var store2 = new FileReplayStore(path, rig.Time);   // the agent started again
            var e2 = new AgentCommandExecutor("ATM001", rig.Catalogue, new CommandHandlerRegistry(rig.Catalogue, [h2]), SigningKeyRing.ForAgent([("k1", rig.GatewayKey)]), rig.Time, replay: store2);
            Assert.Equal(ExecutionStatus.Rejected, (await e2.ExecuteAsync(signed, default)).Status);
            Assert.Equal(0, h2.Calls);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task A_restart_is_never_repeated_but_a_read_only_collection_is_retried()
    {
        var (restart, rig, rh) = Make(_ => new HandlerResult(false, Error: "boom"));
        var r = await restart.ExecuteAsync(rig.GatewayKeys.Sign(Env(rig)), default);
        Assert.Equal(ExecutionStatus.Failed, r.Status);
        Assert.Equal(1, rh.Calls);

        var (collect, rig2, ch) = Make(n => n < 3 ? new HandlerResult(false, Error: "busy") : new HandlerResult(true, "done"), "health.snapshot");
        var r2 = await collect.ExecuteAsync(rig2.GatewayKeys.Sign(Env(rig2, "health.snapshot", p: new Dictionary<string, string>(), approvers: [], level: RiskLevel.Level1)), default);
        Assert.Equal(ExecutionStatus.Completed, r2.Status);
        Assert.Equal(3, ch.Calls);
    }

    [Fact]
    public async Task A_handler_that_throws_is_reported_as_failed_not_crashed()
    {
        var (exec, rig, _) = Make(_ => throw new InvalidOperationException("kaput"));
        var r = await exec.ExecuteAsync(rig.GatewayKeys.Sign(Env(rig)), default);
        Assert.Equal(ExecutionStatus.Failed, r.Status);
        Assert.Contains("kaput", r.Error);
    }

    [Fact]
    public async Task A_command_with_no_handler_is_not_supported()
    {
        var (exec, rig, _) = Make();
        var r = await exec.ExecuteAsync(rig.GatewayKeys.Sign(Env(rig, "health.snapshot", p: new Dictionary<string, string>(), approvers: [], level: RiskLevel.Level1)), default);
        Assert.Equal(ExecutionStatus.Rejected, r.Status);
        Assert.Contains("Not supported", r.Error);
    }

    [Fact]
    public async Task A_rotated_key_works_during_the_overlap_and_a_retired_key_stops_working()
    {
        var rig = new Rig();
        using var newKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var gatewayAfter = SigningKeyRing.ForGateway("k2", newKey, [("k1", rig.GatewayKey)]);
        var agentOverlap = SigningKeyRing.ForAgent([("k1", rig.GatewayKey), ("k2", newKey)]);
        var agentRetired = SigningKeyRing.ForAgent([("k2", newKey)]);
        var envOld = rig.GatewayKeys.Sign(Env(rig));
        var envNew = gatewayAfter.Sign(Env(rig));
        var now = rig.Time.GetUtcNow();
        Assert.Equal(VerifyOutcome.Valid, agentOverlap.Verify(envOld, "ATM001", now, TimeSpan.Zero));
        Assert.Equal(VerifyOutcome.Valid, agentOverlap.Verify(envNew, "ATM001", now, TimeSpan.Zero));
        Assert.Equal(VerifyOutcome.UnknownKey, agentRetired.Verify(envOld, "ATM001", now, TimeSpan.Zero));
        Assert.Equal(VerifyOutcome.Valid, agentRetired.Verify(envNew, "ATM001", now, TimeSpan.Zero));
        Assert.Throws<InvalidOperationException>(() => agentOverlap.Sign(Env(rig)));   // agents hold no signing key
    }

    [Fact]
    public void Parameter_values_cannot_forge_a_field_boundary_in_the_signed_bytes()
    {
        var rig = new Rig();
        var a = Env(rig, p: new Dictionary<string, string> { ["service"] = "Atm360Agent" }) with { CommandId = Guid.Empty, CorrelationId = Guid.Empty };
        var b = a with { Parameters = new Dictionary<string, string> { ["service"] = "Atm360Agent\nlevel=1:3" } };
        Assert.NotEqual(a.Canonical(), b.Canonical());
    }
}

public class AuditTests
{
    [Fact]
    public async Task An_intact_chain_verifies_and_every_kind_of_tampering_is_found()
    {
        var rig = new Rig();
        for (var i = 0; i < 5; i++)
        {
            await rig.Audit.AppendAsync(new AuditEntry("A" + i, "alice", "User", Guid.NewGuid(), null, "ATM001", "detail " + i), default);
        }

        Assert.True((await rig.Audit.VerifyAsync(default)).Intact);

        var rows = await rig.Sink.ReadAllAsync(default);
        rig.Sink.TamperForTest(2, rows[2] with { Entry = rows[2].Entry with { Actor = "mallory" } });
        var v = await rig.Audit.VerifyAsync(default);
        Assert.False(v.Intact);
        Assert.Equal(3, v.BrokenAtSeq);

        rig.Sink.TamperForTest(2, rows[2]);
        Assert.True((await rig.Audit.VerifyAsync(default)).Intact);
        rig.Sink.RemoveForTest(1);
        Assert.False((await rig.Audit.VerifyAsync(default)).Intact);
    }

    [Fact]
    public async Task Someone_with_database_access_but_not_the_key_cannot_rewrite_the_chain()
    {
        var rig = new Rig();
        await rig.Audit.AppendAsync(new AuditEntry("A", "alice", "User", Guid.NewGuid()), default);
        await rig.Audit.AppendAsync(new AuditEntry("B", "alice", "User", Guid.NewGuid()), default);
        var rows = await rig.Sink.ReadAllAsync(default);
        // The attacker recomputes the hashes with the wrong key.
        var forged = HashChainAuditService.Seal(1, rows[0].AtUtc, rows[0].Entry with { Actor = "mallory" }, HashChainAuditService.GenesisHash, new byte[32]);
        Assert.False(HashChainAuditService.Verify([forged, rows[1]], Rig.AuditKey).Intact);
    }
}

public class CertificatePolicyTests
{
    private static X509Certificate2 Cert(string subject, DateTimeOffset from, DateTimeOffset to, int rsaBits = 2048)
    {
        using var rsa = RSA.Create(rsaBits);
        var req = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return req.CreateSelfSigned(from, to);
    }

    private static AgentCertificatePolicy Policy(Rig rig, params string[] revoked) => new(@"CN=([^,]+)", new HashSet<string>(revoked, StringComparer.OrdinalIgnoreCase), TimeSpan.FromDays(30), rig.Time);

    [Fact]
    public void The_certificate_names_the_terminal_and_is_judged_on_dates_revocation_and_key_strength()
    {
        var rig = new Rig();
        var now = rig.Time.GetUtcNow();
        using var good = Cert("CN=ATM001, O=Bank", now.AddDays(-10), now.AddDays(300));
        Assert.Equal((CertificateStatus.Good, "ATM001"), Policy(rig).Evaluate(good));
        using var soon = Cert("CN=ATM001", now.AddDays(-300), now.AddDays(10));
        Assert.Equal(CertificateStatus.RenewSoon, Policy(rig).Evaluate(soon).Status);
        using var expired = Cert("CN=ATM001", now.AddDays(-300), now.AddDays(-1));
        Assert.Equal(CertificateStatus.Expired, Policy(rig).Evaluate(expired).Status);
        using var future = Cert("CN=ATM001", now.AddDays(1), now.AddDays(100));
        Assert.Equal(CertificateStatus.NotYetValid, Policy(rig).Evaluate(future).Status);
        using var noName = Cert("O=Bank", now.AddDays(-1), now.AddDays(100));
        Assert.Equal(CertificateStatus.WrongSubject, Policy(rig).Evaluate(noName).Status);
        using var weak = Cert("CN=ATM001", now.AddDays(-1), now.AddDays(100), 1024);
        Assert.Equal(CertificateStatus.WeakKey, Policy(rig).Evaluate(weak).Status);
        Assert.Equal(CertificateStatus.Revoked, Policy(rig, good.Thumbprint.ToLowerInvariant()).Evaluate(good).Status);
    }

    [Fact]
    public void A_certificate_can_only_act_for_its_own_terminal()
    {
        Assert.True(AgentCertificatePolicy.MatchesTerminal("ATM001", "ATM001"));
        Assert.False(AgentCertificatePolicy.MatchesTerminal("ATM001", "ATM002"));
        Assert.False(AgentCertificatePolicy.MatchesTerminal("ATM001", "atm001"));
        Assert.False(AgentCertificatePolicy.MatchesTerminal(null, "ATM001"));
    }
}
