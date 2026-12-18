using System.Text.Json;
using Atm360.RemoteOperations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Atm360.RemoteOperations.Agent;

/// <summary>
/// Section <c>RemoteOperations:Agent:RebootSimulation</c>. There is no real mode: <c>os.reboot</c> never restarts anything. The facts stand in for what a real run would have to establish;
/// anything left unset is unknown and unknown refuses, so by default every simulated reboot is refused. Two approvals are enforced by the server's dispatcher (Level 3), not here.
/// </summary>
public sealed class RebootSimulationOptions
{
    public const string SectionName = "RemoteOperations:Agent:RebootSimulation";

    public bool Enabled { get; set; }

    public bool? IdentityVerified { get; set; }

    public bool? MaintenanceAuthorized { get; set; }

    public bool? NoActiveTransactions { get; set; }

    public bool? AtmOutOfService { get; set; }

    public bool? NoPendingOperations { get; set; }
}

/// <summary>
/// <c>os.reboot</c>, simulation only. Runs the same preflight a real reboot would (every fact must be positively true, the boot id must be known, and the loop guard allows one
/// reboot per ATM per 24 hours, kept in a file so an agent restart does not reset it), then reports what would have happened. It never calls shutdown, never starts a process,
/// and says in every result that no restart was performed. A restart can only be proven by a new boot id, and none is produced here.
/// </summary>
public sealed class RebootSimulationHandler(RebootSimulationOptions facts, BootEvidence boot, string historyFile, TimeProvider time, string systemDirectory) : ICommandHandler
{
    private static readonly RebootPolicy Policy = new() { ApprovalsRequired = 0 };
    private readonly Lock _gate = new();

    public string CommandType => "os.reboot";

    public Task<HandlerResult> HandleAsync(HandlerContext context, CancellationToken ct)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            var history = new RebootHistory();
            foreach (var at in Load()) { history.Record(new RebootAttempt(context.TerminalId, at, RebootOutcome.Completed)); }
            var rf = new RebootFacts(facts.IdentityVerified, facts.MaintenanceAuthorized, facts.NoActiveTransactions, facts.AtmOutOfService, facts.NoPendingOperations, "dispatcher", [], boot.BootId);
            var problems = RebootPreflight.Evaluate(rf, Policy, history, context.TerminalId, now);
            if (problems.Count > 0) { return Task.FromResult(new HandlerResult(false, null, "SIMULATION refused: " + string.Join(" ", problems))); }

            Save([.. Load(), now]);
            var (exe, args) = RebootCommand.Build(systemDirectory, context.CommandId);
            return Task.FromResult(new HandlerResult(true,
                $"SIMULATION: every reboot precondition holds. A real reboot would run {Path.GetFileName(exe)} {string.Join(' ', args)}. No restart was performed. The boot id is still {boot.BootId}, so nothing here proves a restart."));
        }
    }

    private List<DateTimeOffset> Load()
    {
        try { return File.Exists(historyFile) ? JsonSerializer.Deserialize<List<DateTimeOffset>>(File.ReadAllText(historyFile)) ?? [] : []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return [DateTimeOffset.UtcNow]; }   // unreadable history blocks the simulation rather than allowing it
    }

    private void Save(List<DateTimeOffset> times)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(historyFile))!);
        var tmp = historyFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(times.OrderByDescending(t => t).Take(50)));
        File.Move(tmp, historyFile, overwrite: true);
    }
}

public static class RebootSimulationRegistration
{
    internal static bool Add(IServiceCollection services, IConfiguration configuration, string stateDirectory)
    {
        var o = new RebootSimulationOptions();
        configuration.GetSection(RebootSimulationOptions.SectionName).Bind(o);
        if (!o.Enabled) { return false; }
        if (string.IsNullOrWhiteSpace(stateDirectory)) { throw new InvalidOperationException("RemoteOperations:Agent:StateDirectory is required for the reboot simulation: the boot id and the loop guard history live there."); }
        services.AddSingleton<ICommandHandler>(sp => new RebootSimulationHandler(o, sp.GetRequiredService<BootEvidence>(), Path.Combine(stateDirectory, "reboot-simulation.json"), sp.GetRequiredService<TimeProvider>(), Environment.SystemDirectory));
        return true;
    }
}
