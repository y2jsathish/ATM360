using Atm360.RemoteOperations;
using Atm360.RemoteOperations.Agent;
using Xunit;

namespace Atm360.Ej.Tests;

public class RebootSimulationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("reboot-sim").FullName;
    private readonly BootEvidence _boot = new("a1b2c3d4e5f60718293a4b5c6d7e8f90", DateTimeOffset.UtcNow.AddHours(-3), "inst", false, null);
    private readonly FakeClock _time = new();

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static RebootSimulationOptions AllTrue() => new() { Enabled = true, IdentityVerified = true, MaintenanceAuthorized = true, NoActiveTransactions = true, AtmOutOfService = true, NoPendingOperations = true };

    private RebootSimulationHandler Handler(RebootSimulationOptions o) => new(o, _boot, Path.Combine(_dir, "h.json"), _time, @"C:\Windows\System32");

    private static HandlerContext Ctx() => new(Guid.NewGuid(), Guid.NewGuid(), "ATM001", new Dictionary<string, string>());

    [Fact]
    public void The_command_is_critical_takes_no_parameters_and_the_agent_registry_accepts_its_handler()
    {
        var def = CommandCatalogue.Default.Find("os.reboot");
        Assert.NotNull(def);
        Assert.Equal(RiskClass.Critical, RiskClassifier.For(def!));
        Assert.Empty(def.Parameters);
        Assert.Contains("SIMULATION", def.Title);
        Assert.False(ProhibitionGuard.Check("os.reboot", new Dictionary<string, string>()).Blocked);
        Assert.NotNull(new CommandHandlerRegistry(CommandCatalogue.Default, [Handler(AllTrue())]));
    }

    [Fact]
    public async Task With_every_fact_true_it_reports_what_it_would_do_and_says_nothing_was_restarted()
    {
        var r = await Handler(AllTrue()).HandleAsync(Ctx(), default);
        Assert.True(r.Success);
        Assert.StartsWith("SIMULATION", r.Summary);
        Assert.Contains("No restart was performed", r.Summary);
        Assert.Contains("shutdown.exe", r.Summary);
        Assert.Contains(_boot.BootId, r.Summary);
    }

    [Fact]
    public async Task Unknown_or_false_facts_refuse_and_nothing_is_recorded()
    {
        foreach (var o in new[] { new RebootSimulationOptions { Enabled = true }, AllTrue().With(x => x.AtmOutOfService = false), AllTrue().With(x => x.NoActiveTransactions = null) })
        {
            var r = await Handler(o).HandleAsync(Ctx(), default);
            Assert.False(r.Success);
            Assert.Contains("refused", r.Error);
        }

        Assert.False(File.Exists(Path.Combine(_dir, "h.json")));
    }

    [Fact]
    public async Task The_loop_guard_allows_one_per_day_even_across_a_restart_of_the_agent_and_then_lets_go()
    {
        Assert.True((await Handler(AllTrue()).HandleAsync(Ctx(), default)).Success);
        var again = await Handler(AllTrue()).HandleAsync(Ctx(), default);   // a new handler instance reads the saved history
        Assert.False(again.Success);
        Assert.Contains("already rebooted", again.Error);
        _time.Now = _time.Now.AddHours(25);
        Assert.True((await Handler(AllTrue()).HandleAsync(Ctx(), default)).Success);
    }

    [Fact]
    public async Task An_unreadable_history_file_blocks_rather_than_allows()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "h.json"), "{ not json");
        Assert.False((await Handler(AllTrue()).HandleAsync(Ctx(), default)).Success);
    }

    [Fact]
    public async Task A_missing_boot_id_refuses()
    {
        var h = new RebootSimulationHandler(AllTrue(), _boot with { BootId = string.Empty }, Path.Combine(_dir, "h.json"), _time, @"C:\Windows\System32");
        var r = await h.HandleAsync(Ctx(), default);
        Assert.False(r.Success);
        Assert.Contains("boot id", r.Error);
    }
}

internal static class OptionsExtensions
{
    public static RebootSimulationOptions With(this RebootSimulationOptions o, Action<RebootSimulationOptions> change) { change(o); return o; }
}
