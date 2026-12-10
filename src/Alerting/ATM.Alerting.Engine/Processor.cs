using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atm360.Alerting.Engine;

/// <summary>Tells interested parties (for example the dashboard hub) that an alert changed. A failure here never affects the change.</summary>
public interface IAlertChangeSink
{
    Task ChangedAsync(long alertId, CancellationToken ct);
}

public sealed class NullAlertChangeSink : IAlertChangeSink
{
    public Task ChangedAsync(long alertId, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Counters and state for health reporting and tests.</summary>
public sealed class EngineStatus
{
    private readonly object _gate = new();
    private EngineSnapshot _s = new(false, null, null, 0, 0, 0, null, false);

    public EngineSnapshot Snapshot()
    {
        lock (_gate)
        {
            return _s;
        }
    }

    public void Update(Func<EngineSnapshot, EngineSnapshot> f)
    {
        lock (_gate)
        {
            _s = f(_s);
        }
    }
}

public sealed record EngineSnapshot(bool IsLeader, DateTime? LastCycleUtc, string? LastError, long EventsRead, long AlertsRaised, long NotificationsQueued, DateTime? LastEventReceivedUtc, bool MassSilence);

/// <summary>
/// The alert engine's logic, one pass at a time: <see cref="FeedAsync"/> turns newly stored events into alert changes, <see cref="SweepAsync"/> does
/// everything that happens because time passes (silence, auto-resolve, release, escalation). The hosted service wraps these with leader election and timers.
/// </summary>
public sealed class AlertProcessor(AlertStore store, IOptions<AlertingOptions> options, TimeProvider time, IAlertChangeSink sink, EngineStatus status, ILogger<AlertProcessor> log)
{
    private readonly AlertingOptions _o = options.Value;
    private readonly DeciderOptions _decider = new() { StaleAfter = options.Value.StaleAfter };
    private IReadOnlyList<RuleDef> _rules = [];
    private IReadOnlyList<ChannelDef> _channels = [];
    private IReadOnlyList<EscalationStep> _steps = [];
    private DateTime _cacheLoaded = DateTime.MinValue;
    private readonly Dictionary<int, (AtmFacts? Atm, DateTime At)> _atms = [];
    private DateTime _lastSilent = DateTime.MinValue;
    private readonly Dictionary<Guid, int> _poison = [];

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task RefreshCachesAsync(bool force, CancellationToken ct)
    {
        if (!force && Now - _cacheLoaded < _o.CacheRefresh)
        {
            return;
        }

        _rules = await store.LoadRulesAsync(ct);
        _channels = await store.LoadChannelsAsync(ct);
        _steps = await store.LoadStepsAsync(ct);
        _cacheLoaded = Now;
        _atms.Clear();
    }

    private async Task<AtmFacts?> AtmAsync(int atmId, CancellationToken ct)
    {
        if (_atms.TryGetValue(atmId, out var hit) && Now - hit.At < TimeSpan.FromSeconds(30))
        {
            return hit.Atm;
        }

        var atm = await store.LoadAtmAsync(atmId, ct);
        _atms[atmId] = (atm, Now);
        return atm;
    }

    private IReadOnlyCollection<int> ParentRuleIds => [.. _rules.Where(r => r.Enabled && r.SuppressesChildren).Select(r => r.RuleId)];

    /*================================================================ events */

    /// <summary>Reads the next batch of settled events and applies them. Returns how many were read.</summary>
    public async Task<int> FeedAsync(CancellationToken ct)
    {
        await RefreshCachesAsync(false, ct);
        var cursor = await store.GetCursorAsync(ct);
        var batch = await store.ReadEventsAsync(cursor, Now - _o.SettleDelay, _o.BatchSize, ct);
        if (batch.Count == 0)
        {
            return 0;
        }

        foreach (var (ev, pos) in batch)
        {
            var raising = _rules.Where(r => RuleMatcher.Raises(r, ev)).ToList();
            var clearing = _rules.Where(r => RuleMatcher.Clears(r, ev)).ToList();
            if (raising.Count == 0 && clearing.Count == 0)
            {
                continue;
            }

            var atm = await AtmAsync(ev.AtmId, ct);
            var changed = new List<long>();
            if (atm is not null)
            {
                try
                {
                await store.InTransactionAsync(async tx =>
                {
                    foreach (var rule in raising)
                    {
                        if (await RaiseAsync(tx, rule, ev, atm, causedBy: ev.EventId, replayed: ev.Replayed) is { } id)
                        {
                            changed.Add(id);
                        }
                    }

                    foreach (var rule in clearing)
                    {
                        if (await RecordClearAsync(tx, rule, ev) is { } id)
                        {
                            changed.Add(id);
                        }
                    }

                    await tx.SetCursorAsync(pos);
                    return 0;
                }, ct);
                _poison.Remove(ev.EventId);
                }
                catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is 2601 or 2627)
                {
                    // Another live alert of the same type already exists for this device (raised by hand, or by a second rule with the same AlertType).
                    changed.Clear();
                    log.LogWarning("Event {EventId} was not applied: an alert of the same kind is already live for this device ({Message}).", ev.EventId, ex.Message);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && _poison.GetValueOrDefault(ev.EventId) >= 2)
                {
                    changed.Clear();
                    log.LogError(ex, "Event {EventId} failed three times and is skipped.", ev.EventId);
                    _poison.Remove(ev.EventId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _poison[ev.EventId] = _poison.GetValueOrDefault(ev.EventId) + 1;
                    throw;
                }
            }

            await PublishAsync(changed, ct);
        }

        var last = batch[^1].Position;
        await store.SetCursorAsync(last, ct);
        status.Update(s => s with { EventsRead = s.EventsRead + batch.Count, LastEventReceivedUtc = last.ReceivedUtc });
        return batch.Count;
    }

    private async Task PublishAsync(IEnumerable<long> ids, CancellationToken ct)
    {
        foreach (var id in ids.Distinct())
        {
            try
            {
                await sink.ChangedAsync(id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Could not announce alert {AlertId} to the live feed.", id);
            }
        }
    }

    /// <summary>Applies one raising event for one rule inside the caller's transaction. Returns the alert id when something changed.</summary>
    private async Task<long?> RaiseAsync(StoreTx tx, RuleDef rule, EventFacts ev, AtmFacts atm, Guid causedBy, bool replayed)
    {
        var key = RuleMatcher.DedupKey(rule, ev.AtmId, ev.DeviceId);
        var activeRow = await tx.FindActiveByKeyAsync(key);
        var active = activeRow is null ? null : new ActiveAlert(activeRow.AlertId, activeRow.State, activeRow.Severity, activeRow.LastSeenUtc, activeRow.ClearReportedUtc, activeRow.SuppressReason);
        var recent = active is null ? await tx.FindRecentResolvedAsync(key) : null;
        var parent = active is null && !rule.SuppressesChildren ? await tx.FindActiveParentAsync(ev.AtmId, ParentRuleIds) : null;
        var now = Now;
        var d = AlertDecider.OnRaise(rule, ev, atm, active, recent, parent, now, _decider);

        switch (d.Outcome)
        {
            case RaiseOutcome.AddOccurrence:
                await tx.AddOccurrenceAsync(activeRow!.AlertId, ev.OccurredUtc, d.Severity);
                await tx.AddHistoryAsync(activeRow.AlertId, AlertActions.OccurrenceAdded, activeRow.State, activeRow.State, d.Note);
                if (activeRow.HasEngineState && activeRow.ClearReportedUtc is not null)
                {
                    await tx.SetClearReportedAsync(activeRow.AlertId, null);   // it came back before the hold passed
                }

                return activeRow.AlertId;

            case RaiseOutcome.Reopen:
            {
                var state = d.Suppress ? AlertStates.Suppressed : AlertStates.Open;
                await tx.ReopenAsync(recent!.AlertId, ev.OccurredUtc, d.Severity, state);
                await tx.AddHistoryAsync(recent.AlertId, AlertActions.Reopened, AlertStates.Resolved, state, d.Note);
                await tx.ResetStateForReopenAsync(recent.AlertId, rule.RuleId, d.ParentAlertId, d.SuppressReason, NextEscalation(d, d.Severity), d.ReopenCount, d.FlapWindowStartUtc);
                await NotifyAsync(tx, recent.AlertId, atm, NotificationKinds.Raised, 0, d.Notify, d.Severity, d.Note);
                status.Update(s => s with { AlertsRaised = s.AlertsRaised + 1 });
                return recent.AlertId;
            }

            default:
            {
                var state = d.Suppress ? AlertStates.Suppressed : AlertStates.Open;
                var created = await tx.InsertAlertAsync(ev.AtmId, rule.Scope == RuleScope.Atm ? null : ev.DeviceId, rule.AlertType, rule.Title, d.Severity, state, key, ev.OccurredUtc, causedBy, replayed);
                await tx.AddHistoryAsync(created.Id, AlertActions.Raised, null, state, d.Note);
                await tx.InsertStateAsync(created.Id, rule.RuleId, d.ParentAlertId, d.SuppressReason, NextEscalation(d, d.Severity), 0, null);
                await NotifyAsync(tx, created.Id, atm, NotificationKinds.Raised, 0, d.Notify, d.Severity, d.Note);
                status.Update(s => s with { AlertsRaised = s.AlertsRaised + 1 });
                return created.Id;
            }
        }
    }

    private DateTime? NextEscalation(RaiseDecision d, byte severity) =>
        d.Notify && !d.Suppress ? EscalationPlanner.DueAt(_steps, severity, 1, Now) : null;

    private async Task<long?> RecordClearAsync(StoreTx tx, RuleDef rule, EventFacts ev)
    {
        var key = RuleMatcher.DedupKey(rule, ev.AtmId, ev.DeviceId);
        var row = await tx.FindActiveByKeyAsync(key);
        if (row is null || !row.HasEngineState)
        {
            return null;
        }

        var active = new ActiveAlert(row.AlertId, row.State, row.Severity, row.LastSeenUtc, row.ClearReportedUtc, row.SuppressReason);
        if (!AlertDecider.ShouldRecordClear(active, ev))
        {
            return null;
        }

        await tx.SetClearReportedAsync(row.AlertId, ev.OccurredUtc);
        return row.AlertId;
    }

    /// <summary>Queues one notification per matching channel. Written in the caller's transaction, so it exists exactly when the alert change does.</summary>
    private async Task NotifyAsync(StoreTx tx, long alertId, AtmFacts atm, string kind, byte level, bool send, byte severity, string? note, IEnumerable<ChannelDef>? only = null)
    {
        if (!send)
        {
            return;
        }

        var channels = only is not null ? [.. only] : NotificationRouter.ForState(_channels, kind, severity, atm.Region);
        if (channels.Count == 0)
        {
            return;
        }

        var a = await tx.LoadForNotificationAsync(alertId);
        var payload = PayloadCodec.Serialize(new NotificationPayload(kind, level, a.Uid, atm.TerminalId, atm.Region, a.AlertType, a.Title, Sev.Name(a.Severity), AlertStates.Name(a.State), a.Occurrences, a.First, a.Last, note));
        foreach (var c in channels)
        {
            await tx.EnqueueAsync(NotificationRouter.DedupKey(alertId, kind, level, c.ChannelId, Now), alertId, c.ChannelId, kind, level, payload, Now);
        }

        status.Update(s => s with { NotificationsQueued = s.NotificationsQueued + channels.Count });
    }

    /*================================================================ time */

    public async Task SweepAsync(CancellationToken ct)
    {
        await RefreshCachesAsync(false, ct);
        if (Now - _lastSilent >= _o.SilentSweepInterval)
        {
            _lastSilent = Now;
            await SilentAtmsAsync(ct);
        }

        await ResolveDueAsync(ct);
        await ReleaseSuppressedAsync(ct);
        await ExpireOperatorSuppressionAsync(ct);
        await store.StopEscalationOfHandledAlertsAsync(ct);
        await EscalateAsync(ct);
    }

    private async Task SilentAtmsAsync(CancellationToken ct)
    {
        var rule = _rules.FirstOrDefault(r => r.Enabled && r.EventType == SpecialEvents.SilentAtm);
        if (rule is null)
        {
            return;
        }

        var silent = (await store.GetSilentAtmIdsAsync(ct)).ToHashSet();
        var active = await store.CountActiveAtmsAsync(ct);
        var mass = silent.Count >= _o.MassSilenceMinimum && active > 0 && (double)silent.Count / active >= _o.MassSilenceFraction;
        status.Update(s => s with { MassSilence = mass });
        if (mass)
        {
            log.LogWarning("{Silent} of {Active} ATMs are silent at once. That points to the server or the network, so no ATM-offline alerts are raised until it passes.", silent.Count, active);
        }

        var existing = await store.ActiveForRuleAsync(rule.RuleId, ct);
        var byAtm = existing.ToDictionary(a => a.AtmId);
        var changed = new List<long>();

        if (!mass)
        {
            foreach (var atmId in silent)
            {
                var atm = await AtmAsync(atmId, ct);
                if (atm is null)
                {
                    continue;
                }

                if (byAtm.TryGetValue(atmId, out var row))
                {
                    if (row.ClearReportedUtc is not null)
                    {
                        await store.InTransactionAsync(async tx => { await tx.SetClearReportedAsync(row.AlertId, null); return 0; }, ct);   // silent again
                    }

                    continue;
                }

                var ev = new EventFacts { EventId = Guid.Empty, AtmId = atmId, EventType = SpecialEvents.SilentAtm, Severity = Sev.Critical, OccurredUtc = Now, ReceivedUtc = Now, Detail = "No heartbeat from the ATM." };
                var id = await store.InTransactionAsync(tx => RaiseAsync(tx, rule, ev, atm, Guid.Empty, false), ct);
                if (id is { } created)
                {
                    changed.Add(created);
                }
            }
        }

        // heartbeats are back: mark the alert cleared; it resolves after the hold, like any other
        foreach (var row in existing.Where(a => !silent.Contains(a.AtmId) && a.ClearReportedUtc is null))
        {
            var now = Now;
            await store.InTransactionAsync(async tx => { await tx.SetClearReportedAsync(row.AlertId, now); return 0; }, ct);
            changed.Add(row.AlertId);
        }

        await PublishAsync(changed, ct);
    }

    private async Task ResolveDueAsync(CancellationToken ct)
    {
        var quiet = _rules.Where(r => r.QuietResolveMinutes is not null).Select(r => r.RuleId).ToList();
        var candidates = await store.ResolveCandidatesAsync(quiet, ct);
        var rules = _rules.ToDictionary(r => r.RuleId);
        var changed = new List<long>();
        foreach (var row in candidates)
        {
            if (!rules.TryGetValue(row.RuleId, out var rule))
            {
                continue;
            }

            var why = AlertDecider.ResolveDue(rule, new ActiveAlert(row.AlertId, row.State, row.Severity, row.LastSeenUtc, row.ClearReportedUtc, row.SuppressReason), Now);
            if (why is null)
            {
                continue;
            }

            var resolved = await store.InTransactionAsync(async tx =>
            {
                var fresh = await tx.FindActiveByIdAsync(row.AlertId);
                if (fresh is null || fresh.LastSeenUtc != row.LastSeenUtc || fresh.ClearReportedUtc != row.ClearReportedUtc)
                {
                    return false;   // an operator or a recurrence got there first
                }

                await tx.SetStateAsync(row.AlertId, AlertStates.Resolved, Now, why);
                await tx.AddHistoryAsync(row.AlertId, AlertActions.AutoResolved, fresh.State, AlertStates.Resolved, why);
                await tx.ClearEscalationAsync(row.AlertId);
                var atm = await AtmAsync(row.AtmId, ct);
                if (atm is not null)
                {
                    var told = await tx.NotifiedChannelsAsync(row.AlertId);
                    var channels = _channels.Where(c => told.Contains(c.ChannelId) && c.Enabled && c.NotifyOnResolve);
                    await NotifyAsync(tx, row.AlertId, atm, NotificationKinds.Resolved, 0, true, fresh.Severity, why, channels);
                }

                return true;
            }, ct);
            if (resolved)
            {
                changed.Add(row.AlertId);
            }
        }

        await PublishAsync(changed, ct);
    }

    private async Task ReleaseSuppressedAsync(CancellationToken ct)
    {
        var rows = await store.SuppressedByEngineAsync(ct);
        var changed = new List<long>();
        foreach (var row in rows)
        {
            var atm = await AtmAsync(row.AtmId, ct);
            if (atm is null)
            {
                continue;
            }

            var did = await store.InTransactionAsync(async tx =>
            {
                var fresh = await tx.FindActiveByIdAsync(row.AlertId);
                if (fresh is null || fresh.State != AlertStates.Suppressed || fresh.SuppressReason is null)
                {
                    return false;
                }

                // still covered by a maintenance window or by an active parent (this one or another)?
                var inMaintenance = atm.InMaintenance(Now);
                var parent = await tx.FindActiveParentAsync(row.AtmId, ParentRuleIds);
                if (parent is not null && parent != row.AlertId && row.RuleId != 0 && !(_rules.FirstOrDefault(r => r.RuleId == row.RuleId)?.SuppressesChildren ?? false))
                {
                    if (fresh.SuppressReason != "Parent" || fresh.ParentAlertId != parent)
                    {
                        await tx.SetSuppressionAsync(row.AlertId, "Parent", parent);
                    }

                    return false;
                }

                if (inMaintenance)
                {
                    if (fresh.SuppressReason != "Maintenance")
                    {
                        await tx.SetSuppressionAsync(row.AlertId, "Maintenance", null);
                    }

                    return false;
                }

                var why = fresh.SuppressReason == "Maintenance" ? "Released: maintenance window ended." : "Released: the parent alert ended.";
                await tx.SetStateAsync(row.AlertId, AlertStates.Open);
                await tx.AddHistoryAsync(row.AlertId, AlertActions.Unsuppressed, AlertStates.Suppressed, AlertStates.Open, why);
                await tx.ReleaseStateAsync(row.AlertId, EscalationPlanner.DueAt(_steps, fresh.Severity, 1, Now));
                var rule = _rules.FirstOrDefault(r => r.RuleId == row.RuleId);
                await NotifyAsync(tx, row.AlertId, atm, NotificationKinds.Released, 0, rule?.NotifyOnRaise ?? true, fresh.Severity, why);
                return true;
            }, ct);
            if (did)
            {
                changed.Add(row.AlertId);
            }
        }

        await PublishAsync(changed, ct);
    }

    private async Task ExpireOperatorSuppressionAsync(CancellationToken ct)
    {
        var rows = await store.OperatorSuppressionExpiredAsync(Now, ct);
        var changed = new List<long>();
        foreach (var row in rows)
        {
            var did = await store.InTransactionAsync(async tx =>
            {
                var fresh = await tx.FindActiveByIdAsync(row.AlertId);
                if (fresh is null || fresh.State != AlertStates.Suppressed || fresh.SuppressedUntilUtc is null || fresh.SuppressedUntilUtc > Now)
                {
                    return false;
                }

                const string why = "Suppression period ended.";
                await tx.SetStateAsync(row.AlertId, AlertStates.Open);
                await tx.AddHistoryAsync(row.AlertId, AlertActions.Unsuppressed, AlertStates.Suppressed, AlertStates.Open, why);
                if (fresh.HasEngineState && await AtmAsync(row.AtmId, ct) is { } atm)
                {
                    await tx.ReleaseStateAsync(row.AlertId, EscalationPlanner.DueAt(_steps, fresh.Severity, 1, Now));
                    await NotifyAsync(tx, row.AlertId, atm, NotificationKinds.Released, 0, true, fresh.Severity, why);
                }

                return true;
            }, ct);
            if (did)
            {
                changed.Add(row.AlertId);
            }
        }

        await PublishAsync(changed, ct);
    }

    private async Task EscalateAsync(CancellationToken ct)
    {
        var due = await store.EscalationDueAsync(Now, ct);
        var changed = new List<long>();
        foreach (var row in due)
        {
            var atm = await AtmAsync(row.AtmId, ct);
            if (atm is null)
            {
                continue;
            }

            var did = await store.InTransactionAsync(async tx =>
            {
                var fresh = await tx.FindActiveByIdAsync(row.AlertId);
                if (fresh is null || fresh.State != AlertStates.Open || fresh.NextEscalationUtc is null || fresh.NextEscalationUtc > Now)
                {
                    return false;   // acknowledged, resolved or suppressed since
                }

                var level = (byte)(fresh.EscalationLevel + 1);
                var steps = EscalationPlanner.StepsFor(_steps, fresh.Severity, level);
                var next = EscalationPlanner.DueAt(_steps, fresh.Severity, (byte)(level + 1), Now);
                await tx.SetEscalationAsync(row.AlertId, level, next);
                var note = $"Not acknowledged: escalated to level {level}.";
                await tx.AddHistoryAsync(row.AlertId, AlertActions.Escalated, fresh.State, fresh.State, note);
                await NotifyAsync(tx, row.AlertId, atm, NotificationKinds.Escalated, level, true, fresh.Severity, note, NotificationRouter.ForEscalation(_channels, steps, fresh.Severity, atm.Region));
                return true;
            }, ct);
            if (did)
            {
                changed.Add(row.AlertId);
            }
        }

        await PublishAsync(changed, ct);
    }
}
