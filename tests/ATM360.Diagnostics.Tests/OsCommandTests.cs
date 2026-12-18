using Atm360.Diagnostics;
using Atm360.RemoteOperations;

namespace Atm360.Diagnostics.Tests;

public class OsCommandTests
{
    private const string Sys = "/sys32";

    private sealed class Sink : IBundleSink
    {
        public List<OutboundBundle> Got { get; } = [];

        public Task PublishAsync(OutboundBundle b, CancellationToken ct)
        {
            Got.Add(b);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRunner(ProcessOutput output) : IProcessRunner
    {
        public List<(string Exe, IReadOnlyList<string> Args)> Calls { get; } = [];

        public Task<ProcessOutput> RunAsync(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, int maxChars, CancellationToken ct)
        {
            Calls.Add((executable, arguments));
            return Task.FromResult(output);
        }
    }

    private static (DiagnosticsContext Ctx, Sink Sink, FakeRunner Runner) Make(ProcessOutput? output = null)
    {
        var sink = new Sink();
        var runner = new FakeRunner(output ?? new ProcessOutput(0, "ATM001\n", false, false));
        return (new DiagnosticsContext { TerminalId = "ATM001", Sink = sink, Runner = runner, SystemDirectory = Sys }, sink, runner);
    }

    private static HandlerContext H(string type, params (string, string)[] p) => new(Guid.NewGuid(), Guid.NewGuid(), "ATM001", p.ToDictionary(x => x.Item1, x => x.Item2));

    [Fact]
    public void Catalogue_classes_match_the_fixed_table() => Assert.Equal(CommandCatalogue.CimClassNames.Order(), OsCommands.CimClasses.Keys.Order());

    [Theory]
    [InlineData("diag.hostname", "hostname.exe")]
    [InlineData("diag.ipconfig", "ipconfig.exe")]
    [InlineData("diag.systeminfo", "systeminfo.exe")]
    public void Fixed_programs_get_fixed_arguments(string type, string exe)
    {
        var r = OsCommands.Resolve(type, new Dictionary<string, string>(), Sys);
        Assert.NotNull(r);
        Assert.Equal(Path.Combine(Sys, exe), r.Value.Executable);
        Assert.True(r.Value.Arguments.Count <= 1);
    }

    [Fact]
    public void Sc_query_takes_only_a_listed_state()
    {
        Assert.Equal(["query", "state=", "all"], OsCommands.Resolve("diag.sc.query", new Dictionary<string, string> { ["state"] = "all" }, Sys)!.Value.Arguments);
        Assert.Null(OsCommands.Resolve("diag.sc.query", new Dictionary<string, string> { ["state"] = "all & calc" }, Sys));
    }

    [Theory]
    [InlineData("Win32_BIOS; Remove-Item C:\\ -Recurse")]
    [InlineData("Win32_BIOS | Out-File x")]
    [InlineData("win32_bios")]
    [InlineData("")]
    public void Cim_rejects_anything_not_in_the_class_list(string cls) =>
        Assert.Null(OsCommands.Resolve("diag.wmi", new Dictionary<string, string> { ["class"] = cls }, Sys));

    [Fact]
    public void Cim_script_is_built_only_from_constants()
    {
        foreach (var cls in CommandCatalogue.CimClassNames)
        {
            var r = OsCommands.Resolve("diag.wmi", new Dictionary<string, string> { ["class"] = cls }, Sys)!.Value;
            var script = r.Arguments[^1];
            Assert.StartsWith($"Get-CimInstance -ClassName {cls} | Select-Object ", script);
            Assert.DoesNotContain(';', script);
            Assert.Equal(["-NoProfile", "-NonInteractive", "-Command"], r.Arguments.Take(3));
        }
    }

    [Theory]
    [InlineData("diag.shell")]
    [InlineData("diag.powershell")]
    [InlineData("cmd")]
    public void Unknown_types_resolve_to_nothing(string type) => Assert.Null(OsCommands.Resolve(type, new Dictionary<string, string>(), Sys));

    [Fact]
    public async Task Handler_runs_the_fixed_command_and_publishes_a_redacted_report()
    {
        var (ctx, sink, runner) = Make(new ProcessOutput(0, "Host: ATM001\npassword=hunter2\ncard 4111 1111 1111 1111\n", false, false));
        var r = await new OsCommandHandler(ctx, "diag.systeminfo").HandleAsync(H("diag.systeminfo", ("format", "json")), default);
        Assert.True(r.Success, r.Error);
        Assert.Single(runner.Calls);
        var text = System.Text.Encoding.UTF8.GetString(sink.Got.Single().Content);
        Assert.Contains("ATM001", text);
        Assert.DoesNotContain("hunter2", text);
        Assert.DoesNotContain("4111", text);
    }

    [Fact]
    public async Task Handler_notes_a_timeout_and_a_cut_output()
    {
        var (ctx, sink, _) = Make(new ProcessOutput(-1, "partial\n", true, true));
        var r = await new OsCommandHandler(ctx, "diag.ipconfig").HandleAsync(H("diag.ipconfig", ("format", "json")), default);
        Assert.True(r.Success);
        var text = System.Text.Encoding.UTF8.GetString(sink.Got.Single().Content);
        Assert.Contains("time limit", text);
        Assert.Contains("cut at", text);
    }

    [Fact]
    public async Task A_bad_parameter_never_reaches_the_runner()
    {
        var (ctx, sink, runner) = Make();
        var r = await new OsCommandHandler(ctx, "diag.wmi").HandleAsync(H("diag.wmi", ("class", "Win32_BIOS; calc")), default);
        Assert.False(r.Success);
        Assert.Empty(runner.Calls);
        Assert.Empty(sink.Got);
    }

    [Fact]
    public void New_commands_pass_the_guard_and_are_level_one() =>
        Assert.All(CommandCatalogue.Default.All.Where(d => d.Type.StartsWith("diag.", StringComparison.Ordinal)), d =>
        {
            Assert.Equal(RiskLevel.Level1, d.Level);
            Assert.False(ProhibitionGuard.CheckText(d.Type).Blocked);
        });

    [Fact]
    public async Task The_real_runner_does_not_use_a_shell()
    {
        if (OperatingSystem.IsWindows())
        {
            return;   // the Windows equivalent needs a Windows build agent
        }

        var o = await new SystemProcessRunner().RunAsync("/bin/echo", ["a; echo injected && id"], TimeSpan.FromSeconds(5), 1000, default);
        Assert.Equal(0, o.ExitCode);
        Assert.Equal("a; echo injected && id", o.Text.Trim());
    }

    [Fact]
    public async Task The_real_runner_stops_a_program_at_the_time_limit_and_caps_output()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var slow = await new SystemProcessRunner().RunAsync("/bin/sleep", ["5"], TimeSpan.FromMilliseconds(300), 1000, default);
        Assert.True(slow.TimedOut);
        var big = await new SystemProcessRunner().RunAsync("/usr/bin/seq", ["1", "5000"], TimeSpan.FromSeconds(5), 100, default);
        Assert.True(big.Truncated);
        Assert.True(big.Text.Length <= 100);
    }

    [Fact]
    public async Task A_missing_program_is_a_clean_failure()
    {
        var (ctx, _, _) = Make();
        var ctx2 = new DiagnosticsContext { TerminalId = "ATM001", Sink = new Sink(), Runner = new SystemProcessRunner(), SystemDirectory = "/nonexistent" };
        var r = await new OsCommandHandler(ctx2, "diag.hostname").HandleAsync(H("diag.hostname", ("format", "json")), default);
        Assert.False(r.Success);
        Assert.NotNull(ctx);
    }
}
