using System.Text.Json;
using Atm360.Api.Contracts;
using Atm360.Api.Endpoints;
using Atm360.Api.Security;
using Atm360.Server.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Atm360.Api.Services;

/// <summary>One alert's assignment, read with a raw query so the rest of the alert API does not depend on db/33_AlertWorkflow.sql having been applied.</summary>
public sealed record AssigneeRow(Guid AlertUid, string? AssignedTo, DateTime? AssignedUtc);

/// <summary>Pure input rules for assignment and comments (G-05). Tested without a database.</summary>
public static class AlertWorkflowRules
{
    public const int MaxAssignee = 256;
    public const int MaxComment = 2000;

    public static readonly string[] CommentKinds = ["Comment", "ResolutionNote"];

    /// <summary>Null or blank clears the assignment. Anything else must be 1 to 256 characters with no control characters.</summary>
    public static bool TryNormaliseAssignee(string? input, out string? assignee, out string? error)
    {
        assignee = null;
        error = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return true;
        }

        var t = input.Trim();
        if (t.Length > MaxAssignee)
        {
            error = $"The assignee can be at most {MaxAssignee} characters.";
            return false;
        }

        if (t.Any(char.IsControl))
        {
            error = "The assignee contains control characters.";
            return false;
        }

        assignee = t;
        return true;
    }

    /// <summary>Plain text only. Line breaks and tabs are allowed; other control characters are not. Rendering must still encode it.</summary>
    public static bool TryNormaliseComment(string? input, string? kind, out string body, out string normalisedKind, out string? error)
    {
        body = string.Empty;
        normalisedKind = "Comment";
        error = null;
        if (kind is not null)
        {
            var match = CommentKinds.FirstOrDefault(k => string.Equals(k, kind, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                error = "Kind must be Comment or ResolutionNote.";
                return false;
            }

            normalisedKind = match;
        }

        var t = input?.Trim() ?? string.Empty;
        if (t.Length == 0)
        {
            error = "A comment cannot be empty.";
            return false;
        }

        if (t.Length > MaxComment)
        {
            error = $"A comment can be at most {MaxComment} characters.";
            return false;
        }

        if (t.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
        {
            error = "The comment contains control characters.";
            return false;
        }

        body = t;
        return true;
    }

    /// <summary>Assigning to yourself (or clearing your own assignment) is an Operator action. Anything that touches someone else's assignment needs a Supervisor.</summary>
    public static bool MayChange(string actor, string? currentAssignee, string? newAssignee, bool isSupervisor)
    {
        if (isSupervisor)
        {
            return true;
        }

        static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        var touchesOthers = (currentAssignee is not null && !Same(currentAssignee, actor)) || (newAssignee is not null && !Same(newAssignee, actor));
        return !touchesOthers;
    }

    /// <summary>Missing column (207), missing object (208) or missing permission (229, 230, 262): the migration or the grant has not been applied.</summary>
    public static bool IsSchemaMissing(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is SqlException { Number: 207 or 208 or 229 or 230 or 262 })
            {
                return true;
            }
        }

        return false;
    }
}

public static class AlertEnricher
{
    /// <summary>Adds assignee and age to DTOs. If the G-05 migration has not been applied the alerts are returned without assignee, never with an error.</summary>
    public static async Task<List<AlertDto>> EnrichAsync(Atm360DbContext db, IEnumerable<AlertDto> alerts, ILogger? log, CancellationToken ct)
    {
        var list = alerts.ToList();
        if (list.Count == 0)
        {
            return list;
        }

        var uids = list.Select(a => a.AlertId).Distinct().ToList();
        try
        {
            var rows = await db.Database.SqlQuery<AssigneeRow>($"SELECT AlertUid, AssignedTo, AssignedUtc FROM alr.Alerts")
                .Where(r => uids.Contains(r.AlertUid)).ToListAsync(ct);
            var byUid = rows.ToDictionary(r => r.AlertUid);
            for (var i = 0; i < list.Count; i++)
            {
                if (byUid.TryGetValue(list[i].AlertId, out var r))
                {
                    list[i] = list[i] with { AssignedTo = r.AssignedTo, AssignedUtc = Mapping.Utc(r.AssignedUtc) };
                }
            }
        }
        catch (Exception ex) when (AlertWorkflowRules.IsSchemaMissing(ex))
        {
            log?.LogDebug("Alert assignment is not available: db/33_AlertWorkflow.sql has not been applied.");
        }

        return list;
    }
}

/// <summary>
/// Alert assignment and comments (G-05). Each change is one transaction: the change, an alr.AlertHistory row and the audit record; if the audit append fails the change
/// fails. Neither changes the alert's State. Assignment changes RowVer, so a stale client gets 412 like every other alert command; a comment does not.
/// </summary>
public sealed class AlertWorkflowService(Atm360DbContext db, TimeProvider time, IDashboardNotifier notifier, ILogger<AlertWorkflowService> logger)
{
    public const string SchemaMessage = "Alert assignment and comments need db/33_AlertWorkflow.sql, which has not been applied to this database.";

    public async Task<AlertCommandResult> AssignAsync(Guid alertUid, string? assignee, string? ifMatch, string actor, bool isSupervisor, ScopeContext scope, string? sourceIp, Guid correlationId, CancellationToken ct)
    {
        if (!AlertWorkflowRules.TryNormaliseAssignee(assignee, out var target, out var error))
        {
            return new AlertCommandResult(CommandStatus.Invalid, Error: error);
        }

        var alert = await LoadVisibleAsync(alertUid, scope, ct);
        if (alert is null)
        {
            return new AlertCommandResult(CommandStatus.NotFound);
        }

        if (ifMatch is not null && !string.Equals(ifMatch.Trim('"'), AlertMapper.ETag(alert.RowVer), StringComparison.Ordinal))
        {
            return new AlertCommandResult(CommandStatus.PreconditionFailed, await One(alert, ct), "The alert changed since it was read.");
        }

        if (alert.State > Ref.AlertState.Suppressed)
        {
            return new AlertCommandResult(CommandStatus.Conflict, await One(alert, ct), "A resolved alert cannot be assigned. Reopen it first.");
        }

        string? current;
        try
        {
            current = (await db.Database.SqlQuery<AssigneeRow>($"SELECT AlertUid, AssignedTo, AssignedUtc FROM alr.Alerts").Where(r => r.AlertUid == alertUid).FirstOrDefaultAsync(ct))?.AssignedTo;
        }
        catch (Exception ex) when (AlertWorkflowRules.IsSchemaMissing(ex))
        {
            return new AlertCommandResult(CommandStatus.Unavailable, Error: SchemaMessage);
        }

        if (!AlertWorkflowRules.MayChange(actor, current, target, isSupervisor))
        {
            return new AlertCommandResult(CommandStatus.Forbidden, Error: "Assigning an alert to someone else, or changing someone else's assignment, needs the Supervisor role.");
        }

        if (string.Equals(current, target, StringComparison.Ordinal))
        {
            return new AlertCommandResult(CommandStatus.Ok, await One(alert, ct));
        }

        var now = time.GetUtcNow().UtcDateTime;
        var action = target is null ? Ref.AlertAction.Unassigned : Ref.AlertAction.Assigned;
        var note = target is null ? "Assignment cleared" : $"Assigned to {Trim(target, 200)}";
        db.AlertHistory.Add(new AlertHistoryEntry { AlertId = alert.AlertId, AtUtc = now, Action = action, Actor = Trim(actor, 128), FromState = alert.State, ToState = alert.State, Notes = note });
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            var rows = await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE alr.Alerts SET AssignedTo = {target}, AssignedUtc = {(target is null ? (DateTime?)null : now)} WHERE AlertId = {alert.AlertId} AND RowVer = {alert.RowVer}", ct);
            if (rows == 0)
            {
                await tx.RollbackAsync(ct);
                db.ChangeTracker.Clear();
                return new AlertCommandResult(CommandStatus.Conflict, Error: "The alert was changed by someone else. Read it again and retry.");
            }

            await db.SaveChangesAsync(ct);
            var details = JsonSerializer.Serialize(new { terminal = alert.Atm.TerminalId, from = current, to = target });
            await AuditWriter.AppendAsync(db, "User", actor, "Alert" + RefNames.AlertAction.Name(action), "Alert", alert.AlertUid.ToString(), sourceIp, correlationId, details, ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (AlertWorkflowRules.IsSchemaMissing(ex))
        {
            return new AlertCommandResult(CommandStatus.Unavailable, Error: SchemaMessage);
        }

        await db.Entry(alert).ReloadAsync(ct);
        var dto = await One(alert, ct);
        await PushAsync(alert, dto, ct);
        return new AlertCommandResult(CommandStatus.Ok, dto);
    }

    public async Task<AlertCommandResult> CommentAsync(Guid alertUid, string? body, string? kind, string actor, ScopeContext scope, string? sourceIp, Guid correlationId, CancellationToken ct, AlertCommentResult? created = null)
    {
        if (!AlertWorkflowRules.TryNormaliseComment(body, kind, out var text, out var k, out var error))
        {
            return new AlertCommandResult(CommandStatus.Invalid, Error: error);
        }

        var alert = await LoadVisibleAsync(alertUid, scope, ct);
        if (alert is null)
        {
            return new AlertCommandResult(CommandStatus.NotFound);
        }

        if (k == "ResolutionNote" && alert.State < Ref.AlertState.Resolved)
        {
            return new AlertCommandResult(CommandStatus.Conflict, Error: "A resolution note can only be added to a resolved alert.");
        }

        var now = time.GetUtcNow().UtcDateTime;
        var comment = new AlertComment { AlertId = alert.AlertId, CreatedUtc = now, Author = Trim(actor, 256), Kind = k, Body = text };
        db.AlertComments.Add(comment);
        // The history row says that a comment was added, not what it said: comments can hold personal data and the history is kept for years.
        db.AlertHistory.Add(new AlertHistoryEntry { AlertId = alert.AlertId, AtUtc = now, Action = Ref.AlertAction.Commented, Actor = Trim(actor, 128), FromState = alert.State, ToState = alert.State, Notes = k == "Comment" ? "Comment added" : "Resolution note added" });
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.SaveChangesAsync(ct);
            var details = JsonSerializer.Serialize(new { terminal = alert.Atm.TerminalId, kind = k, length = text.Length });
            await AuditWriter.AppendAsync(db, "User", actor, "AlertCommented", "Alert", alert.AlertUid.ToString(), sourceIp, correlationId, details, ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (AlertWorkflowRules.IsSchemaMissing(ex))
        {
            return new AlertCommandResult(CommandStatus.Unavailable, Error: SchemaMessage);
        }

        created?.Set(new AlertCommentDto(comment.CommentId, Mapping.Utc(comment.CreatedUtc), comment.Author, comment.Kind, comment.Body));
        return new AlertCommandResult(CommandStatus.Ok, await One(alert, ct));
    }

    public async Task<(CommandStatus Status, List<AlertCommentDto>? Items)> ListCommentsAsync(Guid alertUid, ScopeContext scope, CancellationToken ct)
    {
        var alert = await LoadVisibleAsync(alertUid, scope, ct);
        if (alert is null)
        {
            return (CommandStatus.NotFound, null);
        }

        try
        {
            var rows = await db.AlertComments.AsNoTracking().Where(c => c.AlertId == alert.AlertId).OrderBy(c => c.CreatedUtc).ThenBy(c => c.CommentId).Take(500).ToListAsync(ct);
            return (CommandStatus.Ok, rows.Select(c => new AlertCommentDto(c.CommentId, Mapping.Utc(c.CreatedUtc), c.Author, c.Kind, c.Body)).ToList());
        }
        catch (Exception ex) when (AlertWorkflowRules.IsSchemaMissing(ex))
        {
            return (CommandStatus.Unavailable, null);
        }
    }

    private async Task<Alert?> LoadVisibleAsync(Guid alertUid, ScopeContext scope, CancellationToken ct)
    {
        var alert = await db.Alerts.Include(a => a.Atm).ThenInclude(a => a.Vendor).Include(a => a.Device).FirstOrDefaultAsync(a => a.AlertUid == alertUid, ct);
        return alert is null || !scope.Allows(alert.Atm.Region, alert.Atm.Vendor.VendorType) ? null : alert;
    }

    private async Task<AlertDto> One(Alert alert, CancellationToken ct) =>
        (await AlertEnricher.EnrichAsync(db, [AlertMapper.ToDto(alert, time.GetUtcNow().UtcDateTime)], logger, ct))[0];

    private async Task PushAsync(Alert alert, AlertDto dto, CancellationToken ct)
    {
        try
        {
            await notifier.AlertChangedAsync(alert.Atm.TerminalId, alert.Atm.Region, alert.Atm.Vendor.VendorType, dto, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not push alert {Alert} to the dashboard hub. The change is committed.", alert.AlertUid);
        }
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max];
}

/// <summary>Receives the comment that was created, so the endpoint can return it without a second query.</summary>
public sealed class AlertCommentResult
{
    public AlertCommentDto? Value { get; private set; }

    public void Set(AlertCommentDto v) => Value = v;
}
