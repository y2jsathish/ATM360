using System.Security.Cryptography;
using System.Text;

namespace Atm360.RemoteOperations;

/// <summary>
/// Operator side of the control plane. Order of checks, which is also the order of cheapness and of how much a failure should be shown:
/// feature switch, prohibition guard and allow-list, request validation, authorization (role, then scope), idempotency, per-ATM limit, then create.
/// Every refusal of a prohibited request is audited with the actor and what matched.
/// </summary>
public sealed class CommandDispatcher(
    CommandCatalogue catalogue,
    RemoteOperationsOptions options,
    ICommandValidator validator,
    ICommandAuthorizer authorizer,
    ICommandStore store,
    IDeviceDirectory devices,
    ICommandAuditService audit,
    TimeProvider time) : ICommandDispatcher
{
    public async Task<DispatchResult> SubmitAsync(CommandRequest request, OperatorIdentity who, CancellationToken ct)
    {
        var correlation = request.CorrelationId ?? Guid.NewGuid();
        if (!options.Enabled)
        {
            return new DispatchResult(DispatchOutcome.Disabled, Message: "Remote operations are not enabled.");
        }

        var target = await devices.FindByTerminalAsync(request.TerminalId, ct);
        var v = validator.Validate(request, target);
        if (v.IsProhibited)
        {
            await audit.AppendAsync(new AuditEntry("ProhibitedCommandBlocked", who.Name, "User", correlation, null, request.TerminalId,
                $"capability={v.Prohibited!.Capability!.Id}; matched={v.Prohibited.Matched}; type={Clip(request.Type)}", who.SourceIp), ct);
            return new DispatchResult(DispatchOutcome.Prohibited, Message: v.Errors[0]);
        }

        if (!v.IsValid || v.Definition is null || target is null)
        {
            return new DispatchResult(DispatchOutcome.Invalid, Message: string.Join(" ", v.Errors));
        }

        var decision = authorizer.Authorize(who, v.Definition, target);
        if (!decision.Allowed)
        {
            await audit.AppendAsync(new AuditEntry("CommandDenied", who.Name, "User", correlation, null, request.TerminalId, $"type={request.Type}; reason={decision.Reason}", who.SourceIp), ct);
            return new DispatchResult(DispatchOutcome.Forbidden, Message: decision.Reason);
        }

        var hash = HashRequest(request);
        var existing = await store.FindByIdempotencyAsync(who.Name, request.IdempotencyKey, ct);
        if (existing is not null)
        {
            return existing.RequestHash == hash
                ? new DispatchResult(DispatchOutcome.Duplicate, existing)
                : new DispatchResult(DispatchOutcome.Conflict, Message: "The idempotency key was used for a different request.");
        }

        if (await store.CountOpenForAtmAsync(target.AtmId, ct) >= options.MaxOpenCommandsPerAtm)
        {
            return new DispatchResult(DispatchOutcome.Limited, Message: "This ATM already has the maximum number of open commands.");
        }

        var now = time.GetUtcNow();
        var rec = new CommandRecord
        {
            Id = Guid.NewGuid(),
            CorrelationId = correlation,
            RequestedBy = who.Name,
            IdempotencyKey = request.IdempotencyKey,
            RequestHash = hash,
            AtmId = target.AtmId,
            TerminalId = target.TerminalId,
            Region = target.Region,
            Vendor = target.Vendor,
            Type = v.Definition.Type,
            Level = v.Definition.Level,
            Parameters = new Dictionary<string, string>(request.Parameters),
            Reason = request.Reason,
            ChangeTicket = request.ChangeTicket,
            CreatedUtc = now,
            ExpiresUtc = now + options.QueueTimeToLive,
            StateChangedUtc = now,
            ApprovalsRequired = options.ApprovalsFor(v.Definition.Level),
        };

        if (!await store.TryAddAsync(rec, ct))
        {
            var raced = await store.FindByIdempotencyAsync(who.Name, request.IdempotencyKey, ct);
            return raced is not null && raced.RequestHash == hash
                ? new DispatchResult(DispatchOutcome.Duplicate, raced)
                : new DispatchResult(DispatchOutcome.Conflict, Message: "The idempotency key was used for a different request.");
        }

        await audit.AppendAsync(new AuditEntry("CommandSubmitted", who.Name, "User", correlation, rec.Id, rec.TerminalId,
            $"type={rec.Type}; level={(byte)rec.Level}; approvalsRequired={rec.ApprovalsRequired}; ticket={Clip(request.ChangeTicket)}; reason={Clip(request.Reason)}", who.SourceIp), ct);
        return new DispatchResult(DispatchOutcome.Created, await store.GetAsync(rec.Id, ct) ?? rec);
    }

    public async Task<DispatchResult> ApproveAsync(Guid commandId, OperatorIdentity approver, string? comment, CancellationToken ct)
    {
        var rec = await store.GetAsync(commandId, ct);
        if (rec is null || !approver.InScope(rec.Region, rec.Vendor))
        {
            return new DispatchResult(DispatchOutcome.NotFound, Message: "Command not found.");
        }

        var now = time.GetUtcNow();
        if (rec.State != CommandState.Pending || now > rec.ExpiresUtc)
        {
            return new DispatchResult(DispatchOutcome.Conflict, rec, "The command is no longer waiting for approval.");
        }

        if (rec.ApprovalsRequired == 0)
        {
            return new DispatchResult(DispatchOutcome.Conflict, rec, "This command needs no approval.");
        }

        string? refusal = null;
        if (approver.Rank < OpsRoles.Rank(OpsRoles.Supervisor))
        {
            refusal = "Only a Supervisor or Administrator can approve.";
        }
        else if (string.Equals(approver.Name, rec.RequestedBy, StringComparison.OrdinalIgnoreCase))
        {
            refusal = "You cannot approve your own command.";
        }
        else if (rec.Approvals.Any(a => string.Equals(a.Approver, approver.Name, StringComparison.OrdinalIgnoreCase)))
        {
            refusal = "You have already approved this command; a second person is needed.";
        }

        if (refusal is not null)
        {
            await audit.AppendAsync(new AuditEntry("ApprovalDenied", approver.Name, "User", rec.CorrelationId, rec.Id, rec.TerminalId, refusal, approver.SourceIp), ct);
            return new DispatchResult(DispatchOutcome.Forbidden, rec, refusal);
        }

        var updated = rec with { Approvals = [.. rec.Approvals, new Approval(approver.Name, now, Clip(comment))] };
        if (!await store.TryUpdateAsync(updated, rec.Version, ct))
        {
            return new DispatchResult(DispatchOutcome.Conflict, Message: "The command changed; read it again and retry.");
        }

        await audit.AppendAsync(new AuditEntry("CommandApproved", approver.Name, "User", rec.CorrelationId, rec.Id, rec.TerminalId,
            $"approvals={updated.Approvals.Count}/{rec.ApprovalsRequired}", approver.SourceIp), ct);
        return new DispatchResult(DispatchOutcome.Updated, updated with { Version = rec.Version + 1 });
    }

    public async Task<DispatchResult> EmergencyOverrideAsync(Guid commandId, OperatorIdentity admin, string reason, CancellationToken ct)
    {
        var rec = await store.GetAsync(commandId, ct);
        if (rec is null || !admin.InScope(rec.Region, rec.Vendor))
        {
            return new DispatchResult(DispatchOutcome.NotFound, Message: "Command not found.");
        }

        string? refusal = null;
        if (!options.EmergencyOverrideEnabled)
        {
            refusal = "Emergency override is not enabled.";
        }
        else if (admin.Rank < OpsRoles.Rank(OpsRoles.Administrator))
        {
            refusal = "Only an Administrator can use the emergency override.";
        }
        else if (string.Equals(admin.Name, rec.RequestedBy, StringComparison.OrdinalIgnoreCase))
        {
            refusal = "You cannot override your own command.";
        }
        else if (rec.Level == RiskLevel.Level1 || rec.ApprovalsRequired == 0)
        {
            refusal = "This command needs no approval.";
        }
        else if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < options.EmergencyReasonMinimumLength)
        {
            refusal = $"A written reason of at least {options.EmergencyReasonMinimumLength} characters is required.";
        }
        else if (rec.State != CommandState.Pending || time.GetUtcNow() > rec.ExpiresUtc)
        {
            refusal = "The command is no longer waiting for approval.";
        }

        // Defence in depth: an override can release a command from approval but never from the guard. Stored commands are re-checked here.
        var guard = ProhibitionGuard.Check(rec.Type, rec.Parameters);
        if (guard.Blocked || catalogue.Find(rec.Type) is null)
        {
            refusal = "This platform never performs that action; no override applies.";
        }

        if (refusal is not null)
        {
            await audit.AppendAsync(new AuditEntry("EmergencyOverrideDenied", admin.Name, "User", rec.CorrelationId, rec.Id, rec.TerminalId, refusal, admin.SourceIp), ct);
            return new DispatchResult(DispatchOutcome.Forbidden, rec, refusal);
        }

        var updated = rec with { EmergencyOverride = true, OverrideBy = admin.Name, OverrideReason = reason.Trim() };
        if (!await store.TryUpdateAsync(updated, rec.Version, ct))
        {
            return new DispatchResult(DispatchOutcome.Conflict, Message: "The command changed; read it again and retry.");
        }

        await audit.AppendAsync(new AuditEntry("EmergencyOverride", admin.Name, "User", rec.CorrelationId, rec.Id, rec.TerminalId, $"type={rec.Type}; reason={Clip(reason.Trim())}", admin.SourceIp), ct);
        return new DispatchResult(DispatchOutcome.Updated, updated with { Version = rec.Version + 1 });
    }

    public async Task<DispatchResult> CancelAsync(Guid commandId, OperatorIdentity who, string? reason, CancellationToken ct)
    {
        var rec = await store.GetAsync(commandId, ct);
        if (rec is null || !who.InScope(rec.Region, rec.Vendor))
        {
            return new DispatchResult(DispatchOutcome.NotFound, Message: "Command not found.");
        }

        var isOwner = string.Equals(who.Name, rec.RequestedBy, StringComparison.OrdinalIgnoreCase);
        if (!isOwner && who.Rank < OpsRoles.Rank(OpsRoles.Supervisor))
        {
            return new DispatchResult(DispatchOutcome.Forbidden, rec, "Only the requester or a Supervisor can cancel a command.");
        }

        if (rec.State is not (CommandState.Pending or CommandState.Accepted))
        {
            return new DispatchResult(DispatchOutcome.Conflict, rec, "A command that is running or finished cannot be canceled.");
        }

        var updated = rec with { State = CommandState.Canceled, StateChangedUtc = time.GetUtcNow(), Error = Clip(reason) };
        if (!await store.TryUpdateAsync(updated, rec.Version, ct))
        {
            return new DispatchResult(DispatchOutcome.Conflict, Message: "The command changed; read it again and retry.");
        }

        await audit.AppendAsync(new AuditEntry("CommandCanceled", who.Name, "User", rec.CorrelationId, rec.Id, rec.TerminalId, Clip(reason), who.SourceIp), ct);
        return new DispatchResult(DispatchOutcome.Updated, updated with { Version = rec.Version + 1 });
    }

    internal static string HashRequest(CommandRequest r)
    {
        var sb = new StringBuilder();
        sb.Append(r.TerminalId).Append('\n').Append(r.Type).Append('\n').Append(r.Reason).Append('\n').Append(r.ChangeTicket);
        foreach (var (k, v) in r.Parameters.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            sb.Append('\n').Append(k.Length).Append(':').Append(k).Append('=').Append(v.Length).Append(':').Append(v);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    internal static string? Clip(string? s) => s is null ? null : s.Length <= 300 ? s : s[..300];
}
