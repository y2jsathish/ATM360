using System.Globalization;

namespace Atm360.RemoteOperations;

/// <summary>Where a reboot request is. Losing the agent's connection moves it to <see cref="AgentLost"/> and no further; only proof of a new boot moves it on.</summary>
public enum RebootState : byte
{
    Requested = 1,
    Approved = 2,
    PreflightPassed = 3,
    AgentAcknowledged = 4,
    ShutdownIssued = 5,
    AgentLost = 6,
    AgentReturned = 7,
    BootVerified = 8,
    ServicesVerified = 9,
    MonitoringRecovered = 10,
    Completed = 11,
    Failed = 12,
    TimedOut = 13,
    Rejected = 14,
}

/// <summary>What the server knows before a reboot may start. A null means "could not be established", and the check fails closed on it.</summary>
public sealed record RebootFacts(
    bool? IdentityVerified,
    bool? MaintenanceAuthorized,
    bool? NoActiveTransactions,
    bool? AtmOutOfService,
    bool? NoPendingOperations,
    string RequestedBy,
    IReadOnlyList<string> Approvers,
    string? BootIdBefore);

public sealed class RebootPolicy
{
    /// <summary>Reboots allowed per ATM inside <see cref="Window"/>. One by default, so a loop cannot start by itself.</summary>
    public int MaxPerWindow { get; init; } = 1;

    public TimeSpan Window { get; init; } = TimeSpan.FromHours(24);

    /// <summary>How long the agent may stay away after the shutdown before the request is marked failed.</summary>
    public TimeSpan ReturnTimeout { get; init; } = TimeSpan.FromMinutes(20);

    /// <summary>How long the checks after the agent returns may take.</summary>
    public TimeSpan VerifyTimeout { get; init; } = TimeSpan.FromMinutes(15);

    public int ApprovalsRequired { get; init; } = 2;
}

public enum RebootOutcome : byte
{
    Completed = 1,
    Failed = 2,
    TimedOut = 3,
    Rejected = 4,
}

public sealed record RebootAttempt(string TerminalId, DateTimeOffset StartedUtc, RebootOutcome Outcome);

/// <summary>Reboot history per ATM and the administrator's release of a block. A failed or timed-out reboot blocks the next one until someone clears it.</summary>
public sealed class RebootHistory
{
    private readonly List<RebootAttempt> _attempts = [];
    private readonly Dictionary<string, DateTimeOffset> _clearedAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public void Record(RebootAttempt a)
    {
        lock (_gate)
        {
            _attempts.Add(a);
        }
    }

    /// <summary>An administrator releases the block after looking at the ATM. Attempts before this moment no longer block.</summary>
    public void ClearBlock(string terminalId, DateTimeOffset now)
    {
        lock (_gate)
        {
            _clearedAt[terminalId] = now;
        }
    }

    public IReadOnlyList<string> Violations(string terminalId, RebootPolicy policy, DateTimeOffset now)
    {
        lock (_gate)
        {
            var mine = _attempts.Where(a => string.Equals(a.TerminalId, terminalId, StringComparison.OrdinalIgnoreCase)).OrderBy(a => a.StartedUtc).ToList();
            var cleared = _clearedAt.GetValueOrDefault(terminalId, DateTimeOffset.MinValue);
            var list = new List<string>();
            if (mine.Count(a => a.Outcome != RebootOutcome.Rejected && a.StartedUtc > now - policy.Window) >= policy.MaxPerWindow)
            {
                list.Add($"This ATM was already rebooted {policy.MaxPerWindow} time(s) in the last {policy.Window.TotalHours.ToString("0.#", CultureInfo.InvariantCulture)} hours.");
            }

            var last = mine.LastOrDefault(a => a.Outcome != RebootOutcome.Rejected);
            if (last is not null && last.Outcome is RebootOutcome.Failed or RebootOutcome.TimedOut && last.StartedUtc > cleared)
            {
                list.Add("The last reboot of this ATM failed or timed out; an administrator must clear the block first.");
            }

            return list;
        }
    }
}

public static class RebootPreflight
{
    /// <summary>Every reason the reboot may not start. An empty list is the only way to proceed.</summary>
    public static IReadOnlyList<string> Evaluate(RebootFacts f, RebootPolicy policy, RebootHistory history, string terminalId, DateTimeOffset now)
    {
        var e = new List<string>();
        void Need(bool? ok, string message)
        {
            if (ok is not true)
            {
                e.Add(ok is null ? message + " (could not be established)" : message);
            }
        }

        Need(f.IdentityVerified, "The ATM identity is not verified");
        Need(f.MaintenanceAuthorized, "There is no maintenance authorization");
        Need(f.NoActiveTransactions, "A customer transaction may be active");
        Need(f.AtmOutOfService, "The ATM is not out of service");
        Need(f.NoPendingOperations, "Other operations are pending on this ATM");
        var real = f.Approvers.Where(a => !string.Equals(a, f.RequestedBy, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (real < policy.ApprovalsRequired)
        {
            e.Add($"Needs {policy.ApprovalsRequired} approvals from people other than the requester; has {real}.");
        }

        if (string.IsNullOrEmpty(f.BootIdBefore))
        {
            e.Add("The ATM's current boot id is unknown, so a restart could not be proven afterwards.");
        }

        e.AddRange(history.Violations(terminalId, policy, now));
        return e;
    }
}

public sealed record RebootStep(RebootState State, DateTimeOffset AtUtc, string? Detail);

/// <summary>The persisted record of one reboot request. It lives on the server, so it carries on when the agent's connection is lost.</summary>
public sealed record RebootRecord(
    Guid CommandId,
    string TerminalId,
    RebootState State,
    string? BootIdBefore,
    string? BootIdAfter,
    DateTimeOffset StartedUtc,
    DateTimeOffset UpdatedUtc,
    DateTimeOffset? ShutdownUtc,
    IReadOnlyList<RebootStep> Steps)
{
    public bool IsFinal => State is RebootState.Completed or RebootState.Failed or RebootState.TimedOut or RebootState.Rejected;
}

public interface IRebootStore
{
    RebootRecord? Get(Guid commandId);

    void Save(RebootRecord record);
}

public sealed class InMemoryRebootStore : IRebootStore
{
    private readonly Dictionary<Guid, RebootRecord> _records = [];
    private readonly Lock _gate = new();

    public RebootRecord? Get(Guid commandId)
    {
        lock (_gate)
        {
            return _records.GetValueOrDefault(commandId);
        }
    }

    public void Save(RebootRecord record)
    {
        lock (_gate)
        {
            _records[record.CommandId] = record;
        }
    }
}

public sealed record AgentReturn(string BootId, bool WindowsRunning, DateTimeOffset AtUtc);

/// <summary>
/// Drives a reboot request through its states. Each method loads the record, applies one rule and saves it, so the process can stop between any two calls
/// (a server restart, a lost agent) and carry on from the store. Rules that matter:
/// disconnection alone never completes anything; the agent coming back with the same boot id proves no restart and is not progress; completion needs a new
/// boot id, Windows running, the agent and XFS services verified and device monitoring recovered; a timeout or a failed check marks the request failed and
/// blocks the next reboot of that ATM until an administrator clears it. This class never restarts a machine: the agent's executor does that, after its own checks.
/// </summary>
public sealed class RebootWorkflow(IRebootStore store, RebootHistory history, RebootPolicy policy, TimeProvider time)
{
    public RebootRecord Request(Guid commandId, string terminalId, RebootFacts facts)
    {
        var now = time.GetUtcNow();
        var problems = RebootPreflight.Evaluate(facts, policy, history, terminalId, now);
        if (problems.Count > 0)
        {
            history.Record(new RebootAttempt(terminalId, now, RebootOutcome.Rejected));
            return Save(new RebootRecord(commandId, terminalId, RebootState.Rejected, facts.BootIdBefore, null, now, now, null, [new(RebootState.Rejected, now, string.Join(" ", problems))]));
        }

        var steps = new List<RebootStep> { new(RebootState.Requested, now, null), new(RebootState.Approved, now, string.Join(",", facts.Approvers)), new(RebootState.PreflightPassed, now, null) };
        return Save(new RebootRecord(commandId, terminalId, RebootState.PreflightPassed, facts.BootIdBefore, null, now, now, null, steps));
    }

    public RebootRecord AgentAcknowledged(Guid id) => Step(id, RebootState.PreflightPassed, RebootState.AgentAcknowledged, null);

    /// <summary>Called when the agent reports it has handed the restart to the operating system. This is when the attempt counts against the loop guard.</summary>
    public RebootRecord ShutdownIssued(Guid id)
    {
        var r = Load(id);
        var now = time.GetUtcNow();
        if (r.State != RebootState.AgentAcknowledged)
        {
            return r;
        }

        history.Record(new RebootAttempt(r.TerminalId, now, RebootOutcome.Completed));   // counted from here; replaced by the real outcome when it is known
        return Save(Next(r, RebootState.ShutdownIssued, null) with { ShutdownUtc = now });
    }

    /// <summary>The agent stopped answering. Moves on only from ShutdownIssued, and only to AgentLost. It is not success.</summary>
    public RebootRecord AgentDisconnected(Guid id) => Step(id, RebootState.ShutdownIssued, RebootState.AgentLost, "agent connection lost");

    public RebootRecord AgentReconnected(Guid id, AgentReturn back)
    {
        var r = Load(id);
        if (r.IsFinal || r.State is not (RebootState.ShutdownIssued or RebootState.AgentLost))
        {
            return r;
        }

        if (string.Equals(back.BootId, r.BootIdBefore, StringComparison.Ordinal))
        {
            // Same boot: the agent only lost its connection, or restarted on its own. No restart is proven.
            return Save(r with { UpdatedUtc = time.GetUtcNow(), Steps = [.. r.Steps, new(r.State, time.GetUtcNow(), "agent returned with the same boot id; no restart proven")] });
        }

        var n = Save(Next(r, RebootState.AgentReturned, "new boot id") with { BootIdAfter = back.BootId });
        return back.WindowsRunning ? Save(Next(n, RebootState.BootVerified, "Windows running")) : n;
    }

    public RebootRecord ServicesVerified(Guid id, bool agentServiceRunning, bool xfsServicesRunning) =>
        Check(id, RebootState.BootVerified, RebootState.ServicesVerified, agentServiceRunning && xfsServicesRunning, $"agent service={agentServiceRunning}, XFS services={xfsServicesRunning}");

    public RebootRecord MonitoringRecovered(Guid id, bool recovered) =>
        Check(id, RebootState.ServicesVerified, RebootState.MonitoringRecovered, recovered, $"device monitoring recovered={recovered}");

    public RebootRecord Complete(Guid id)
    {
        var r = Load(id);
        return r.State == RebootState.MonitoringRecovered && !string.IsNullOrEmpty(r.BootIdAfter) && r.BootIdAfter != r.BootIdBefore
            ? Finish(Next(r, RebootState.Completed, null), RebootOutcome.Completed)
            : r;
    }

    /// <summary>Called periodically. Marks a request that has waited too long as timed out.</summary>
    public RebootRecord CheckTimeout(Guid id)
    {
        var r = Load(id);
        var now = time.GetUtcNow();
        var limit = r.State switch
        {
            RebootState.ShutdownIssued or RebootState.AgentLost => r.ShutdownUtc + policy.ReturnTimeout,
            RebootState.AgentReturned or RebootState.BootVerified or RebootState.ServicesVerified or RebootState.MonitoringRecovered => r.UpdatedUtc + policy.VerifyTimeout,
            RebootState.AgentAcknowledged or RebootState.PreflightPassed => r.UpdatedUtc + policy.ReturnTimeout,
            _ => null,
        };
        return limit is not null && now > limit ? Finish(Next(r, RebootState.TimedOut, "no progress before the time limit"), RebootOutcome.TimedOut) : r;
    }

    private RebootRecord Check(Guid id, RebootState from, RebootState to, bool ok, string detail)
    {
        var r = Load(id);
        if (r.State != from)
        {
            return r;
        }

        return ok ? Save(Next(r, to, detail)) : Finish(Next(r, RebootState.Failed, detail), RebootOutcome.Failed);
    }

    private RebootRecord Step(Guid id, RebootState from, RebootState to, string? detail)
    {
        var r = Load(id);
        return r.State == from ? Save(Next(r, to, detail)) : r;
    }

    private RebootRecord Finish(RebootRecord r, RebootOutcome outcome)
    {
        // The attempt was recorded at shutdown; the outcome replaces it so a failure blocks the next reboot.
        history.Record(new RebootAttempt(r.TerminalId, r.ShutdownUtc ?? r.StartedUtc, outcome));
        return Save(r);
    }

    private RebootRecord Next(RebootRecord r, RebootState to, string? detail)
    {
        var now = time.GetUtcNow();
        return r with { State = to, UpdatedUtc = now, Steps = [.. r.Steps, new(to, now, detail)] };
    }

    private RebootRecord Load(Guid id) => store.Get(id) ?? throw new KeyNotFoundException("Unknown reboot request.");

    private RebootRecord Save(RebootRecord r)
    {
        store.Save(r);
        return r;
    }
}

/// <summary>The fixed command line the agent hands to the operating system. No part comes from the request. Building it here lets a test prove that; running it belongs to the agent's executor, which is not enabled by default.</summary>
public static class RebootCommand
{
    public static (string Executable, IReadOnlyList<string> Arguments) Build(string systemDirectory, Guid commandId) =>
        (Path.Combine(systemDirectory, "shutdown.exe"), ["/r", "/t", "30", "/c", "ATM360 approved maintenance restart " + commandId.ToString("N")]);
}
