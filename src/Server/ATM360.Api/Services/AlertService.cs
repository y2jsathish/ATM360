using System.Text.Json;
using Atm360.Api.Contracts;
using Atm360.Api.Security;
using Atm360.Server.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Services;

public enum AlertCommandKind
{
    Acknowledge,
    Suppress,
    Unsuppress,
    Resolve,
    Reopen,
}

public readonly record struct Transition(bool Allowed, bool NoChange, byte NewState, byte Action, string? Error);

/// <summary>The alert life cycle (Phase 2): which command is legal in which state. Pure, so it is tested without a database.</summary>
public static class AlertTransitions
{
    public static Transition Evaluate(AlertCommandKind command, byte state)
    {
        static Transition Ok(byte to, byte action) => new(true, false, to, action, null);
        static Transition Same(byte state) => new(true, true, state, 0, null);
        static Transition No(string why) => new(false, false, 0, 0, why);
        var name = RefNames.AlertState.Name(state);

        return command switch
        {
            AlertCommandKind.Acknowledge => state switch
            {
                Ref.AlertState.Open => Ok(Ref.AlertState.Acknowledged, Ref.AlertAction.Acknowledged),
                Ref.AlertState.Acknowledged => Same(state),
                _ => No($"An alert that is {name} cannot be acknowledged."),
            },
            AlertCommandKind.Suppress => state switch
            {
                Ref.AlertState.Open or Ref.AlertState.Acknowledged or Ref.AlertState.Suppressed => Ok(Ref.AlertState.Suppressed, Ref.AlertAction.Suppressed),
                _ => No($"An alert that is {name} cannot be suppressed."),
            },
            AlertCommandKind.Unsuppress => state == Ref.AlertState.Suppressed
                ? Ok(Ref.AlertState.Open, Ref.AlertAction.Unsuppressed)
                : No($"Only a suppressed alert can be unsuppressed; this one is {name}."),
            AlertCommandKind.Resolve => state switch
            {
                Ref.AlertState.Open or Ref.AlertState.Acknowledged or Ref.AlertState.Suppressed => Ok(Ref.AlertState.Resolved, Ref.AlertAction.Resolved),
                Ref.AlertState.Resolved => Same(state),
                _ => No($"An alert that is {name} cannot be resolved."),
            },
            AlertCommandKind.Reopen => state == Ref.AlertState.Resolved
                ? Ok(Ref.AlertState.Open, Ref.AlertAction.Reopened)
                : No($"Only a resolved alert can be reopened; this one is {name}."),
            _ => No("Unknown command."),
        };
    }
}

public enum CommandStatus
{
    Ok,
    NotFound,
    Invalid,
    PreconditionFailed,
    Conflict,
    Forbidden,
    Unavailable,
}

public sealed record AlertCommandResult(CommandStatus Status, AlertDto? Alert = null, string? Error = null);

public sealed record AlertCommand(AlertCommandKind Kind, string? Note = null, string? Reason = null, DateTimeOffset? Until = null, string? IfMatch = null);

/// <summary>
/// Executes alert commands. Each command is one transaction that updates the alert, appends its history row and appends the audit record. If the
/// audit append fails the command fails: an unaudited action must not happen. Visibility is checked first and an invisible alert is reported as
/// not found, so existence is not leaked across scopes.
/// </summary>
public sealed class AlertService(Atm360DbContext db, IOptions<ApiOptions> options, TimeProvider time, IDashboardNotifier notifier, ILogger<AlertService> logger)
{
    public async Task<AlertCommandResult> ExecuteAsync(Guid alertUid, AlertCommand cmd, string actor, ScopeContext scope, string? sourceIp, Guid correlationId, CancellationToken ct)
    {
        var alert = await db.Alerts.Include(a => a.Atm).ThenInclude(a => a.Vendor).Include(a => a.Device)
            .FirstOrDefaultAsync(a => a.AlertUid == alertUid, ct);
        if (alert is null || !scope.Allows(alert.Atm.Region, alert.Atm.Vendor.VendorType))
        {
            return new AlertCommandResult(CommandStatus.NotFound);
        }

        if (cmd.IfMatch is not null && !string.Equals(cmd.IfMatch.Trim('"'), AlertMapper.ETag(alert.RowVer), StringComparison.Ordinal))
        {
            return new AlertCommandResult(CommandStatus.PreconditionFailed, AlertMapper.ToDto(alert), "The alert changed since it was read.");
        }

        var validation = Validate(cmd);
        if (validation is not null)
        {
            return new AlertCommandResult(CommandStatus.Invalid, Error: validation);
        }

        var t = AlertTransitions.Evaluate(cmd.Kind, alert.State);
        if (!t.Allowed)
        {
            return new AlertCommandResult(CommandStatus.Conflict, AlertMapper.ToDto(alert), t.Error);
        }

        if (t.NoChange)
        {
            return new AlertCommandResult(CommandStatus.Ok, AlertMapper.ToDto(alert));
        }

        var now = time.GetUtcNow().UtcDateTime;
        var from = alert.State;
        alert.State = t.NewState;
        switch (cmd.Kind)
        {
            case AlertCommandKind.Acknowledge:
                alert.AcknowledgedUtc = now;
                alert.AcknowledgedBy = Trim(actor, 128);
                break;
            case AlertCommandKind.Suppress:
                alert.SuppressedUntilUtc = cmd.Until!.Value.UtcDateTime;
                break;
            case AlertCommandKind.Unsuppress:
                alert.SuppressedUntilUtc = null;
                alert.AcknowledgedUtc = null;
                alert.AcknowledgedBy = null;
                break;
            case AlertCommandKind.Resolve:
                alert.ResolvedUtc = now;
                alert.ResolutionReason = Trim(cmd.Reason!, 200);
                alert.SuppressedUntilUtc = null;
                break;
            case AlertCommandKind.Reopen:
                alert.ResolvedUtc = null;
                alert.ResolutionReason = null;
                alert.AcknowledgedUtc = null;
                alert.AcknowledgedBy = null;
                break;
        }

        var notes = cmd.Kind == AlertCommandKind.Suppress || cmd.Kind == AlertCommandKind.Resolve ? cmd.Reason : cmd.Note;
        db.AlertHistory.Add(new AlertHistoryEntry
        {
            AlertId = alert.AlertId,
            AtUtc = now,
            Action = t.Action,
            Actor = Trim(actor, 128),
            FromState = from,
            ToState = t.NewState,
            Notes = notes is null ? null : Trim(notes, 400),
        });

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.SaveChangesAsync(ct);
            var details = JsonSerializer.Serialize(new { from = RefNames.AlertState.Name(from), to = RefNames.AlertState.Name(t.NewState), terminal = alert.Atm.TerminalId, note = notes is null ? null : Trim(notes, 400) });
            await AuditWriter.AppendAsync(db, "User", actor, "Alert" + RefNames.AlertAction.Name(t.Action), "Alert", alert.AlertUid.ToString(), sourceIp, correlationId, details, ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return new AlertCommandResult(CommandStatus.Conflict, Error: "The alert was changed by someone else. Read it again and retry.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return new AlertCommandResult(CommandStatus.Conflict, Error: "Another live alert of the same kind already exists for this device.");
        }

        var dto = (await AlertEnricher.EnrichAsync(db, [AlertMapper.ToDto(alert, now)], logger, ct))[0];
        try
        {
            await notifier.AlertChangedAsync(alert.Atm.TerminalId, alert.Atm.Region, alert.Atm.Vendor.VendorType, dto, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not push alert {Alert} to the dashboard hub. The change is committed.", alert.AlertUid);
        }

        return new AlertCommandResult(CommandStatus.Ok, dto);
    }

    private string? Validate(AlertCommand cmd)
    {
        switch (cmd.Kind)
        {
            case AlertCommandKind.Suppress:
                if (string.IsNullOrWhiteSpace(cmd.Reason))
                {
                    return "A reason is required to suppress an alert.";
                }

                var now = time.GetUtcNow();
                if (cmd.Until is null || cmd.Until <= now)
                {
                    return "Until must be in the future.";
                }

                if (cmd.Until > now.AddHours(options.Value.Alerts.MaxSuppressionHours))
                {
                    return $"An alert can be suppressed for at most {options.Value.Alerts.MaxSuppressionHours} hours.";
                }

                break;
            case AlertCommandKind.Resolve:
                if (string.IsNullOrWhiteSpace(cmd.Reason))
                {
                    return "A reason is required to resolve an alert.";
                }

                break;
        }

        if (cmd.Reason is { Length: > 200 } && cmd.Kind is AlertCommandKind.Resolve)
        {
            return "The reason can be at most 200 characters.";
        }

        if ((cmd.Note ?? cmd.Reason) is { Length: > 400 })
        {
            return "Notes can be at most 400 characters.";
        }

        return null;
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max];
}

public static class AlertMapper
{
    public static string ETag(byte[] rowVer) => Convert.ToBase64String(rowVer);

    public static AlertDto ToDto(Alert a, DateTime? now = null) => new(
        a.AlertUid,
        a.Atm.TerminalId,
        a.Device?.LogicalName,
        a.AlertType,
        a.Title,
        RefNames.SeverityLevel.Name(a.Severity),
        RefNames.AlertState.Name(a.State),
        a.CorrelationKey,
        a.OccurrenceCount,
        a.FirstSeenUtc,
        a.LastSeenUtc,
        a.AcknowledgedUtc,
        a.AcknowledgedBy,
        a.SuppressedUntilUtc,
        a.ResolvedUtc,
        a.ResolutionReason,
        ETag(a.RowVer),
        AgeMinutes: now is null ? null : (int)Math.Clamp(((a.ResolvedUtc ?? now.Value) - a.FirstSeenUtc).TotalMinutes, 0, int.MaxValue));
}

public static class AuditWriter
{
    public static Task AppendAsync(Atm360DbContext db, string actorType, string actor, string action, string entityType, string? entityId, string? sourceIp, Guid? correlationId, string? details, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"EXEC aud.usp_AppendAuditLog @ActorType={actorType}, @Actor={actor}, @Action={action}, @EntityType={entityType}, @EntityId={entityId}, @SourceIp={sourceIp}, @CorrelationId={correlationId}, @Details={details}",
            ct);
}
