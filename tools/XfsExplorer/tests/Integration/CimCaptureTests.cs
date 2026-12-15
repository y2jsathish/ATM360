using Atm360.Xfs.Platform.Registry;
using Atm360.Xfs;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.Diagnostics;
using Atm360.XfsExplorer.Storage;
using Atm360.XfsExplorer.TestSupport;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.IntegrationTests;

/// <summary>End to end through the session with a fake XFS manager. The category and layout are SYNTHETIC test values, not CIM definitions.</summary>
public class CimCaptureTests
{
    private const string Defs = """
    { "source": "SYNTHETIC test layout", "verified": true, "cashUnitInfoCategory": 99001,
      "layout": { "root": "R", "structs": {
          "R": [ { "name": "N", "type": "u16" }, { "name": "Items", "type": "ptrStructPtrArray", "struct": "I", "count": "N" } ],
          "I": [ { "name": "Cur", "type": "chars", "length": 3 }, { "name": "Qty", "type": "u32" } ] } },
      "canonical": { "unitsField": "Items", "currency": "Cur", "noteCount": "Qty" } }
    """;

    private static (ExplorerSession Session, FakeXfsNative Fake) Make()
    {
        var fake = new FakeXfsNative();
        fake.Payloads[1301] = Payloads.Words(0, 0, 0, 0);
        var host = new ExplorerXfsHost(fake, new FakePump());
        var session = new ExplorerSession(host, new InMemoryXfsRegistry(), new PhysicalFileProbe(), new ProcessModuleLister(), ExplorerStore.InMemory(),
            new MachineFacts("ATM-9", "Windows", "10", true, false, "/sys", null), null, new AllReadableProbe());
        return (session, fake);
    }

    [Fact]
    public void Arguments_are_validated()
    {
        Assert.Null(CimCaptureArguments.TryParse(["--cim-cash-units"], out var e1));
        Assert.Contains("--service", e1, StringComparison.Ordinal);
        Assert.Null(CimCaptureArguments.TryParse(["--cim-cash-units", "--service", "X", "--timeout", "0"], out _));
        Assert.Null(CimCaptureArguments.TryParse(["--cim-cash-units", "--service", "X", "--bogus"], out _));
        var ok = CimCaptureArguments.TryParse(["--cim-cash-units", "--service", "DN_CimRm4V", "--out", "o"], out _);
        Assert.Equal("DN_CimRm4V", ok!.Service);
        Assert.Null(ok.DefinitionsPath);
    }

    [Fact]
    public async Task Without_definitions_the_command_connects_but_sends_no_cash_unit_query_and_still_exports()
    {
        var (session, fake) = Make();
        await using var disposer = session;
        var folder = Path.Combine(Path.GetTempPath(), "cim-" + Guid.NewGuid().ToString("N"));
        try
        {
            var args = CimCaptureArguments.TryParse(["--cim-cash-units", "--service", "CIM30", "--out", folder], out _)!;
            var writer = new StringWriter();
            var code = await CimCaptureCommand.RunAsync(session, args, writer);

            Assert.Equal(1, code); // NotConfigured is not a success
            Assert.Contains("NotConfigured", writer.ToString(), StringComparison.Ordinal);
            Assert.Equal(0, fake.Count("GetInfo"));
            Assert.Equal(0, fake.ExecuteCalls);
            Assert.True(File.Exists(Path.Combine(folder, "CimCashUnits.json")));
            Assert.True(File.Exists(Path.Combine(folder, "CimCashUnits.md")));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
    }

    [Fact]
    public async Task Invalid_definitions_stop_before_any_device_call()
    {
        var (session, fake) = Make();
        await using var disposer = session;
        var dir = Path.Combine(Path.GetTempPath(), "cimd-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "d.json");
            File.WriteAllText(file, """{ "verified": true }""");
            var args = CimCaptureArguments.TryParse(["--cim-cash-units", "--service", "CIM30", "--definitions", file, "--out", Path.Combine(dir, "o")], out _)!;
            var code = await CimCaptureCommand.RunAsync(session, args, new StringWriter());
            Assert.Equal(2, code);
            Assert.DoesNotContain(fake.Calls, c => c.StartsWith("Open", StringComparison.Ordinal));
            Assert.Equal(0, fake.Count("GetInfo"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task A_rejected_category_is_exported_with_its_reason_and_counters_are_never_touched()
    {
        var (session, fake) = Make();
        await using var disposer = session;
        fake.GetInfoErrors[99001] = (int)XfsResultCode.InvalidCategory;
        _ = session.AddManualService("CIM30", DeviceClassId.Cim);
        _ = await session.ConnectAsync("CIM30");
        var r = await session.CaptureCimCashUnitsAsync("CIM30", CimDefinitions.Parse(Defs));
        Assert.Equal(CimCaptureStatus.QueryFailed, r.Status);
        var files = session.Export(Path.Combine(Path.GetTempPath(), "cime-" + Guid.NewGuid().ToString("N")));
        try
        {
            var json = File.ReadAllText(files.First(f => f.Path.EndsWith("CimCashUnits.json", StringComparison.Ordinal)).Path);
            Assert.Contains("QueryFailed", json, StringComparison.Ordinal);
            Assert.Equal(0, fake.ExecuteCalls);
            Assert.DoesNotContain(fake.Calls, c => c.Contains("Execute", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(files[0].Path)!, true);
        }
    }

    [Fact]
    public async Task The_shipped_3_50_definitions_query_1303_once_and_stop_on_InvalidCategory()
    {
        var (session, fake) = Make();
        await using var disposer = session;
        fake.GetInfoErrors[1303] = (int)XfsResultCode.InvalidCategory;
        var defs = CimDefinitions.Load(Path.Combine(FindRoot(), "tools", "XfsExplorer", "docs", "cim-definitions.cwa16926-15-3.50.json"));
        _ = session.AddManualService("CIM30", DeviceClassId.Cim);
        _ = await session.ConnectAsync("CIM30");
        var r = await session.CaptureCimCashUnitsAsync("CIM30", defs);
        Assert.Equal(CimCaptureStatus.QueryFailed, r.Status);
        Assert.Equal(1, fake.Calls.Count(c => c == "GetInfo:1303"));   // one query, no retry, no neighbouring category
        Assert.DoesNotContain(fake.Calls, c => c.StartsWith("GetInfo:1304", StringComparison.Ordinal) || c.StartsWith("GetInfo:1314", StringComparison.Ordinal));
        Assert.Equal(0, fake.ExecuteCalls);
    }

    private static string FindRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "ATM360.sln")))
        {
            d = d.Parent;
        }

        return d?.FullName ?? throw new DirectoryNotFoundException("repository root");
    }
}

public class CimInventoryCommandTests
{
    private static string Defs => Path.Combine(SafetyTests_Root(), "tools", "XfsExplorer", "docs", "cim-definitions.cwa16926-15-3.50.json");

    private static string SafetyTests_Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "ATM360.sln")))
        {
            d = d.Parent;
        }

        return d!.FullName;
    }

    [Fact]
    public void Inventory_needs_definitions_and_is_exclusive_with_raw_only()
    {
        Assert.Null(CimCaptureArguments.TryParse(["--cim-cash-units", "--service", "X", "--inventory"], out var e));
        Assert.Contains("--definitions", e, StringComparison.Ordinal);
        Assert.Null(CimCaptureArguments.TryParse(["--cim-cash-units", "--service", "X", "--inventory", "--definitions", "d.json", "--raw-only"], out _));
        var ok = CimCaptureArguments.TryParse(["--cim-cash-units", "--service", "X", "--inventory", "--definitions", "d.json"], out _);
        Assert.True(ok!.Inventory);
        Assert.Null(ok.DnNativePath); // no dn-values.json is required
    }

    [Fact]
    public async Task The_inventory_command_issues_one_1303_query_and_exports_CIMLogicalUnits_without_a_dn_values_file()
    {
        var fake = new FakeXfsNative();
        fake.GetInfoErrors[1303] = (int)XfsResultCode.InvalidCategory;
        fake.Payloads[1301] = Payloads.Words(0, 0, 0, 0);
        var host = new ExplorerXfsHost(fake, new FakePump());
        await using var session = new ExplorerSession(host, new InMemoryXfsRegistry(), new PhysicalFileProbe(), new ProcessModuleLister(), ExplorerStore.InMemory(),
            new MachineFacts("ATM-9", "Windows", "10", true, false, "/sys", null), null, new AllReadableProbe());
        var folder = Path.Combine(Path.GetTempPath(), "cimi-" + Guid.NewGuid().ToString("N"));
        try
        {
            var args = CimCaptureArguments.TryParse(["--cim-cash-units", "--service", "CIM30", "--inventory", "--definitions", Defs, "--out", folder], out _)!;
            var writer = new StringWriter();
            var code = await CimCaptureCommand.RunAsync(session, args, writer);
            Assert.Equal(1, code);                                   // the query was rejected: not a success
            Assert.Equal(1, fake.Calls.Count(c => c == "GetInfo:1303"));
            Assert.Equal(0, fake.ExecuteCalls);
            var json = File.ReadAllText(Path.Combine(folder, "CIMLogicalUnits.json"));
            Assert.Contains("UNVERIFIED against DN diagnostics", json, StringComparison.Ordinal);
            Assert.Contains("QueryFailed", json, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(folder, "CIMLogicalUnits.txt")));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
    }
}
