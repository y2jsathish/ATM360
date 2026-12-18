using Atm360.RemoteOperations;

namespace Atm360.RemoteOperations.Tests;

public class ResetExemptionTests
{
    [Theory]
    [InlineData("IDC")]
    [InlineData("CDM")]
    [InlineData("CIM")]
    [InlineData("PTR")]
    [InlineData("SIU")]
    public void The_five_class_codes_pass_only_on_device_reset(string code)
    {
        Assert.False(ProhibitionGuard.Check("device.reset", new Dictionary<string, string> { ["deviceClass"] = code }).Blocked);
        var shouldStayBlocked = code is "IDC" or "CDM" or "CIM";   // PTR and SIU were never blocked words
        Assert.Equal(shouldStayBlocked, ProhibitionGuard.Check("device.action", new Dictionary<string, string> { ["deviceClass"] = code }).Blocked);
        Assert.Equal(shouldStayBlocked, ProhibitionGuard.Check("device.reset", new Dictionary<string, string> { ["target"] = code }).Blocked);
    }

    [Theory]
    [InlineData("idc")]
    [InlineData("IDC ")]
    [InlineData("CDM,CIM")]
    [InlineData("cash dispense")]
    public void Variants_and_other_words_stay_blocked(string value)
    {
        Assert.True(ProhibitionGuard.Check("device.reset", new Dictionary<string, string> { ["deviceClass"] = value }).Blocked);
    }

    [Fact]
    public void Dispense_and_card_commands_stay_blocked_even_with_the_exempt_type()
    {
        Assert.True(ProhibitionGuard.Check("device.reset", new Dictionary<string, string> { ["deviceClass"] = "CDM", ["action"] = "Dispense" }).Blocked);
        Assert.True(ProhibitionGuard.Check("device.reset", new Dictionary<string, string> { ["deviceClass"] = "CDM", ["note"] = "retract" }).Blocked);
        Assert.True(ProhibitionGuard.Check("cdm.dispense", null).Blocked);
        Assert.True(ProhibitionGuard.Check("cash.reset", null).Blocked);
    }

    [Fact]
    public void Catalogue_accepts_a_reset_definition_but_not_a_lookalike()
    {
        var ok = new CommandDefinition("device.reset", "Reset a device", RiskLevel.Level3, TimeSpan.FromMinutes(5), false,
            [new("deviceClass", ParamKind.Choice, true, ProhibitionGuard.ResetDeviceClasses)]);
        _ = new CommandCatalogue([ok]);

        var other = ok with { Type = "device.restart" };
        Assert.Throws<InvalidOperationException>(() => new CommandCatalogue([other]));
        var extra = ok with { Parameters = [new("deviceClass", ParamKind.Choice, true, ["IDC", "dispenser"])] };
        Assert.Throws<InvalidOperationException>(() => new CommandCatalogue([extra]));
    }
}

public class RiskClassTests
{
    [Theory]
    [InlineData("health.snapshot", RiskLevel.Level1, RiskClass.Low)]
    [InlineData("logs.collect", RiskLevel.Level1, RiskClass.Medium)]
    [InlineData("services.restart", RiskLevel.Level2, RiskClass.High)]
    [InlineData("device.reset", RiskLevel.Level3, RiskClass.High)]
    [InlineData("os.reboot", RiskLevel.Level3, RiskClass.Critical)]
    [InlineData("atmapp.restart", RiskLevel.Level3, RiskClass.Critical)]
    public void Derived_from_level_and_type(string type, RiskLevel level, RiskClass expected) => Assert.Equal(expected, RiskClassifier.For(type, level));

    [Fact]
    public void Every_default_command_has_a_class() => Assert.All(CommandCatalogue.Default.All, d => Assert.True(Enum.IsDefined(RiskClassifier.For(d))));
}

public sealed class PathPolicyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("atm360-path-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData("a.log")]
    [InlineData("sub/b.log")]
    [InlineData("sub\\c.log")]
    public void Plain_names_resolve_inside_the_root(string name)
    {
        var r = PathPolicy.Resolve(_root, name);
        Assert.True(r.Ok, r.Reason);
        Assert.StartsWith(_root, r.FullPath);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("a/../../x")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows\\x")]
    [InlineData("\\\\server\\share\\x")]
    [InlineData("a.log:stream")]
    [InlineData("CON")]
    [InlineData("a/NUL.txt")]
    [InlineData("a\0b")]
    [InlineData("trailing.")]
    [InlineData("")]
    [InlineData("a//b")]
    public void Escapes_and_odd_names_are_refused(string name) => Assert.False(PathPolicy.Resolve(_root, name).Ok);

    [Fact]
    public void Relative_root_is_refused() => Assert.False(PathPolicy.Resolve("relative", "a.log").Ok);

    [Fact]
    public void Symbolic_link_escape_is_refused()
    {
        if (OperatingSystem.IsWindows())
        {
            return;   // creating links needs a privilege on Windows; the same code path runs, but this test is exercised on Linux CI only
        }

        var outside = Directory.CreateTempSubdirectory("atm360-outside-").FullName;
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_root, "lnk"), outside);
            Assert.False(PathPolicy.Resolve(_root, "lnk/secret.txt").Ok);
            File.WriteAllText(Path.Combine(outside, "t"), "x");
            File.CreateSymbolicLink(Path.Combine(_root, "flink"), Path.Combine(outside, "t"));
            Assert.False(PathPolicy.Resolve(_root, "flink").Ok);
        }
        finally
        {
            Directory.Delete(outside, true);
        }
    }

    [Theory]
    [InlineData("a.exe", true)]
    [InlineData("a.PS1", true)]
    [InlineData("a.log", false)]
    public void Executables_are_recognised(string name, bool expected) => Assert.Equal(expected, PathPolicy.IsExecutable(name));
}

public class TransferNameTests
{
    [Theory]
    [InlineData("Logs/app/today.log")]
    [InlineData("EJ_1/2026-01/a.jrn")]
    public void Good_names_are_accepted_and_split_into_root_and_relative(string name)
    {
        Assert.True(PathPolicy.IsSafeTransferName(name, out var root, out var rel));
        Assert.Equal(name[..name.IndexOf('/', StringComparison.Ordinal)], root);
        Assert.Equal(name[(root.Length + 1)..], rel);
    }

    [Theory]
    [InlineData("")]
    [InlineData("noslash.txt")]
    [InlineData("/Logs/a.log")]
    [InlineData("Logs/")]
    [InlineData("Logs/../secret.txt")]
    [InlineData("Logs/a/../../b")]
    [InlineData("C:/Windows/system.ini")]
    [InlineData("Logs/C:/x")]
    [InlineData("Logs\\a.log")]
    [InlineData("\\\\server\\share/a")]
    [InlineData("Logs/a*.log")]
    [InlineData("Logs/con")]
    [InlineData("Logs/a.log.")]
    [InlineData("Lo gs/a.log")]
    [InlineData("../a/b")]
    public void Unsafe_names_are_refused(string name) => Assert.False(PathPolicy.IsSafeTransferName(name, out _, out _));

    [Fact]
    public void The_validator_applies_the_check_and_the_longer_name_limit_to_file_name_parameters()
    {
        var def = CommandCatalogue.Default.Find("file.pull")!;
        Assert.Empty(CommandValidator.CheckParameters(def, new Dictionary<string, string> { ["name"] = "Logs/" + new string('a', 100) + ".log" }));
        Assert.NotEmpty(CommandValidator.CheckParameters(def, new Dictionary<string, string> { ["name"] = "Logs/../x" }));
        Assert.NotEmpty(CommandValidator.CheckParameters(def, new Dictionary<string, string>()));
        Assert.NotEmpty(CommandValidator.CheckParameters(def, new Dictionary<string, string> { ["name"] = "Logs/" + new string('a', 300) }));
    }

    [Fact]
    public void File_pull_is_classified_as_data_leaving_the_atm()
    {
        var def = CommandCatalogue.Default.Find("file.pull")!;
        Assert.Equal(RiskClass.Medium, RiskClassifier.For(def));
    }
}

public class FilePushDefinitionTests
{
    private static readonly string Hash = new('a', 64);

    [Fact]
    public void File_push_is_critical_needs_all_three_parameters_and_is_not_safe_to_repeat()
    {
        var def = CommandCatalogue.Default.Find("file.push")!;
        Assert.Equal(RiskLevel.Level3, def.Level);
        Assert.Equal(RiskClass.Critical, RiskClassifier.For(def));
        Assert.False(def.SafeToRepeat);
        Assert.Empty(CommandValidator.CheckParameters(def, new Dictionary<string, string> { ["name"] = "Config/new.json", ["source"] = "Outbound/new.json", ["sha256"] = Hash }));
        foreach (var missing in new[] { "name", "source", "sha256" })
        {
            var p = new Dictionary<string, string> { ["name"] = "Config/new.json", ["source"] = "Outbound/new.json", ["sha256"] = Hash };
            p.Remove(missing);
            Assert.NotEmpty(CommandValidator.CheckParameters(def, p));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public void A_bad_hash_is_refused(string hash) =>
        Assert.NotEmpty(CommandValidator.CheckParameters(CommandCatalogue.Default.Find("file.push")!, new Dictionary<string, string> { ["name"] = "Config/a.json", ["source"] = "Outbound/a.json", ["sha256"] = hash }));

    [Theory]
    [InlineData("a.exe")] [InlineData("b.PS1")] [InlineData("c.hta")] [InlineData("d.jar")] [InlineData("e.cpl")]
    public void Script_and_program_types_count_as_executable(string name) => Assert.True(PathPolicy.IsExecutable(name));
}
