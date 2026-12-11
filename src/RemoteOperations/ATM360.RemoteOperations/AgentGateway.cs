namespace Atm360.RemoteOperations;

public enum GatewayOutcome
{
    Ok,
    NotFound,
    Conflict,
}

public sealed record GatewayResult(GatewayOutcome Outcome, CommandRecord? Command = null, string? Message = null)
{
    public bool Ok => Outcome == GatewayOutcome.Ok;
}

/// <summary>
/// Agent side of the control plane, on the server. The caller has already authenticated the agent with its client certificate, and passes the terminal id
/// from that certificate, never from the request body; every method checks the command belongs to that terminal.
/// An agent polls (it never accepts an inbound connection, so the ATM's firewall stays closed to the network) and receives a signed envelope.
/// </summary>
public sealed class AgentGateway(
    CommandCatalogue catalogue,
    RemoteOperationsOptions options,
    ICommandStore store,
    SigningKeyRing keys,
    ICommandAuditService audit,
    TimeProvider time,
    Func<double>? jitter = null)
{
    private readonly Func<double> _jitter = jitter ?? (() => Random.Shared.NextDouble());

    /// <summary>The next deliverable command for this terminal, signed, or null. Delivery attempts, leases and back-off are applied here.</summary>
    public async Task<SignedEnvelope?> LeaseNextAsync(string terminalId, CancellationToken ct)
    {
        if (!options.Enabled)
        {
            return null;
        }

        var now = time.GetUtcNow();
        foreach (var rec in await store.ListOpenForTerminalAsync(terminalId, ct))
        {
            if (rec.State != CommandState.Pending || now > rec.ExpiresUtc || rec.DeliveryAttempts >= options.MaxDeliveryAttempts)
            {
                continue;
            }

            if (!ApprovalsValid(rec, now) || (rec.NextDeliveryUtc is { } next && next > now) || (rec.LeaseUntilUtc is { } lease && lease > now))
            {
                continue;
            }

            // Checked again at the moment of signing: the catalogue, the site switch and the guard all apply to what is about to leave the building.
            var def = catalogue.Find(rec.Type);
            var guard = ProhibitionGuard.Check(rec.Type, rec.Parameters);
            if (guard.Blocked || def is null || !options.EnabledCommandTypes.Contains(rec.Type) || CommandValidator.CheckParameters(def, rec.Parameters).Any())
            {
                var why = guard.Blocked ? $"prohibited ({guard.Capability!.Id})" : "no longer allowed";
                if (await TryMoveAsync(rec, CommandState.Failed, now, error: $"Refused at signing: {why}."))
                {
                    await audit.AppendAsync(new AuditEntry(guard.Blocked ? "ProhibitedCommandBlocked" : "CommandRefusedAtSigning", "gateway", "System", rec.CorrelationId, rec.Id, rec.TerminalId, why), ct);
                }

                continue;
            }

            var attempts = rec.DeliveryAttempts + 1;
            var leased = rec with
            {
                DeliveryAttempts = attempts,
                LeaseUntilUtc = now + options.LeaseDuration,
                NextDeliveryUtc = now + RetryPolicy.Delay(attempts, options.RetryBaseDelay, options.RetryMaxDelay, _jitter()),
            };
            if (!await store.TryUpdateAsync(leased, rec.Version, ct))
            {
                continue;   // another node took it
            }

            var expires = now + options.EnvelopeValidity;
            if (rec.ExpiresUtc < expires)
            {
                expires = rec.ExpiresUtc;
            }

            var env = new CommandEnvelope(rec.Id, rec.CorrelationId, rec.TerminalId, rec.Type, rec.Level, rec.Parameters, now, expires, rec.RequestedBy,
                [.. rec.Approvals.Select(a => a.Approver)], rec.EmergencyOverride, attempts);
            await audit.AppendAsync(new AuditEntry("CommandDelivered", "gateway", "System", rec.CorrelationId, rec.Id, rec.TerminalId, $"attempt={attempts}"), ct);
            return keys.Sign(env);
        }

        return null;
    }

    public Task<GatewayResult> AcceptAsync(Guid id, string terminalId, CancellationToken ct) => MoveAsync(id, terminalId, CommandState.Accepted, "CommandAccepted", null, null, ct);

    public Task<GatewayResult> StartAsync(Guid id, string terminalId, CancellationToken ct) => MoveAsync(id, terminalId, CommandState.Executing, "CommandExecuting", null, null, ct);

    public Task<GatewayResult> RejectAsync(Guid id, string terminalId, string reason, CancellationToken ct) =>
        MoveAsync(id, terminalId, CommandState.Failed, "CommandRejectedByAgent", null, CommandDispatcher.Clip(reason), ct);

    public Task<GatewayResult> CompleteAsync(Guid id, string terminalId, bool success, string? summary, string? error, CancellationToken ct) =>
        MoveAsync(id, terminalId, success ? CommandState.Completed : CommandState.Failed, success ? "CommandCompleted" : "CommandFailed", CommandDispatcher.Clip(summary), CommandDispatcher.Clip(error), ct);

    /// <summary>Times out commands that waited too long or ran too long, and fails those that could not be delivered. Run by the worker on an interval.</summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var changed = 0;
        foreach (var rec in await store.ListOpenAsync(ct))
        {
            var timeout = catalogue.Find(rec.Type)?.Timeout ?? TimeSpan.FromMinutes(10);
            (CommandState To, string Why)? move = rec.State switch
            {
                CommandState.Pending when now > rec.ExpiresUtc => (CommandState.TimedOut, "Not delivered or approved before it expired."),
                CommandState.Pending when rec.DeliveryAttempts >= options.MaxDeliveryAttempts && (rec.LeaseUntilUtc ?? DateTimeOffset.MinValue) <= now =>
                    (CommandState.Failed, $"Not accepted by the agent after {rec.DeliveryAttempts} delivery attempts."),
                CommandState.Accepted when now > rec.StateChangedUtc + timeout => (CommandState.TimedOut, "The agent accepted the command but did not start it in time."),
                CommandState.Executing when now > (rec.ExecutionStartedUtc ?? rec.StateChangedUtc) + timeout => (CommandState.TimedOut, "The command ran longer than its time limit."),
                _ => null,
            };
            if (move is { } m && await TryMoveAsync(rec, m.To, now, error: m.Why))
            {
                await audit.AppendAsync(new AuditEntry(m.To == CommandState.TimedOut ? "CommandTimedOut" : "CommandFailed", "gateway", "System", rec.CorrelationId, rec.Id, rec.TerminalId, m.Why), ct);
                changed++;
            }
        }

        return changed;
    }

    private bool ApprovalsValid(CommandRecord rec, DateTimeOffset now)
    {
        if (rec.EmergencyOverride || rec.ApprovalsRequired == 0)
        {
            return true;
        }

        // An approval older than the validity window no longer counts, so the approvals have to be recent and all present together.
        return rec.Approvals.Where(a => now - a.AtUtc <= options.ApprovalValidity).Select(a => a.Approver).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= rec.ApprovalsRequired;
    }

    private async Task<bool> TryMoveAsync(CommandRecord rec, CommandState to, DateTimeOffset now, string? result = null, string? error = null)
    {
        if (!CommandStateMachine.CanMove(rec.State, to))
        {
            return false;
        }

        var updated = rec with
        {
            State = to,
            StateChangedUtc = now,
            Result = result ?? rec.Result,
            Error = error ?? rec.Error,
            ExecutionStartedUtc = to == CommandState.Executing ? now : rec.ExecutionStartedUtc,
            LeaseUntilUtc = null,
        };
        return await store.TryUpdateAsync(updated, rec.Version, CancellationToken.None);
    }

    private async Task<GatewayResult> MoveAsync(Guid id, string terminalId, CommandState to, string action, string? result, string? error, CancellationToken ct)
    {
        var rec = await store.GetAsync(id, ct);
        if (rec is null || !string.Equals(rec.TerminalId, terminalId, StringComparison.Ordinal))
        {
            return new GatewayResult(GatewayOutcome.NotFound, Message: "Command not found.");
        }

        if (rec.State == to)
        {
            return new GatewayResult(GatewayOutcome.Ok, rec);   // a retried report is not an error
        }

        if (!CommandStateMachine.CanMove(rec.State, to))
        {
            return new GatewayResult(GatewayOutcome.Conflict, rec, $"A {rec.State} command cannot become {to}.");
        }

        if (!await TryMoveAsync(rec, to, time.GetUtcNow(), result, error))
        {
            return new GatewayResult(GatewayOutcome.Conflict, rec, "The command changed; retry.");
        }

        await audit.AppendAsync(new AuditEntry(action, terminalId, "Agent", rec.CorrelationId, rec.Id, terminalId, error ?? result), ct);
        return new GatewayResult(GatewayOutcome.Ok, await store.GetAsync(id, ct));
    }
}
