using Atm360.Xfs.Platform.Registry;
using System.Runtime.InteropServices;
using Atm360.Xfs;
using Atm360.Xfs.Events;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.Diagnostics;
using Atm360.XfsExplorer.Diagnostics.Certification;
using Atm360.XfsExplorer.Diagnostics.Tools;
using Atm360.XfsExplorer.TestSupport;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.Tests;

public class CertificationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static EnvironmentSnapshot Env(string? vendor = "Diebold Nixdorf (ProBase)", bool is64 = false, string? dll = @"C:\Windows\SysWOW64\msxfs.dll") => new(
        T0, "ATM-1", "Windows 10 IoT", "10.0.19044", true, is64, dll, "3.30.0.1", true, "3.30", vendor, null,
        [new XfsRegistryView(@"HKLM\SOFTWARE\WOW6432Node\XFS", "32-bit", true,
            [new LogicalServiceInfo("CDM30", DeviceClassId.Cdm, "CDM", "DN_CDM", "dn_cdm.dll", "3.30", null), new LogicalServiceInfo("IDC30", DeviceClassId.Idc, "IDC", "DN_IDC", "dn_idc.dll", "3.20", null)],
            [new ServiceProviderInfo("DN_CDM", "dn_cdm.dll", "DN", "3.30", @"C:\dn_cdm.dll", true), new ServiceProviderInfo("DN_IDC", "dn_idc.dll", "DN", "3.20", @"C:\dn_idc.dll", true)])],
        [], []);

    private static ConnectionInfo Conn(string name, DeviceClassId c, ConnectionState s = ConnectionState.Connected, string? err = null) =>
        new(name, c, s, s == ConnectionState.Connected ? (ushort)5 : null, "3.30", "3.20", 0, err, T0, 5);

    private static StatusCapture Status(string name, DeviceClassId c, string state = "Online", string signals = "(none)", bool ok = true, string? json = "{}", string hex = "0000  00 00 01 00\n") =>
        new(T0, name, c, DeviceClasses.StatusCategory(c), 5, ok, ok ? 0 : -14, ok ? null : "failed",
            new RawXfsResult(1, 5, 0, 0, null, 0x10, 4, false, hex, null), json,
            new Dictionary<string, string> { ["deviceState"] = state, ["signals"] = signals }, HealthColor.Green);

    private static CertificationInput Input(LabEnvironmentInput? lab = null, EnvironmentSnapshot? env = null, IReadOnlyList<ConnectionInfo>? conns = null, IReadOnlyList<StatusCapture>? statuses = null) =>
        new(env ?? Env(), conns ?? [Conn("CDM30", DeviceClassId.Cdm), Conn("IDC30", DeviceClassId.Idc)],
            statuses ?? [Status("CDM30", DeviceClassId.Cdm), Status("IDC30", DeviceClassId.Idc)],
            lab ?? new LabEnvironmentInput("DN 200", "1.2.3", "1.0.0", "DieboldNixdorf"), "Tester One");

    private static CheckResult Case(CertificationRun r, string id) => r.Results.Single(x => x.CaseId == id);

    [Fact]
    public void Run_AutomatesWhatItCan_AndLeavesTheRestManual()
    {
        var run = new CertificationEngine().Run(Input());

        foreach (var id in new[] { "GEN-001", "GEN-004", "GEN-005", "GEN-006" })
        {
            Assert.Equal(CheckOutcome.Manual, Case(run, id).Outcome);
        }

        Assert.Equal(CheckOutcome.Pass, Case(run, "GEN-002").Outcome);
        Assert.Equal(CheckOutcome.Pass, Case(run, "GEN-003").Outcome);
        Assert.Equal(CheckOutcome.Pass, Case(run, "CD-001").Outcome);
        Assert.Equal(CheckOutcome.Pass, Case(run, "CR-001").Outcome);
        Assert.Equal(CheckOutcome.NotApplicable, Case(run, "PR-001").Outcome);
        Assert.False(run.AnyFailure);
    }

    [Fact]
    public void Gen003_FailsWhileAnyOfTheSixFieldsIsBlank()
    {
        var run = new CertificationEngine().Run(Input(lab: new LabEnvironmentInput(null, "1.2", null, null)));

        var gen3 = Case(run, "GEN-003");
        Assert.Equal(CheckOutcome.Fail, gen3.Outcome);
        Assert.Contains("ATM model", gen3.Detail, StringComparison.Ordinal);
        Assert.Contains("ATM360 build", gen3.Detail, StringComparison.Ordinal);
        Assert.Equal(CheckOutcome.Manual, Case(run, "GEN-002").Outcome); // no expected vendor entered
    }

    [Fact]
    public void Gen002_FailsOnAVendorMismatch()
    {
        var run = new CertificationEngine().Run(Input(lab: new LabEnvironmentInput("m", "f", "b", "NCR")));
        Assert.Equal(CheckOutcome.Fail, Case(run, "GEN-002").Outcome);
    }

    [Fact]
    public void BaselineFails_OnAFaultedOrUnreadDevice()
    {
        var run = new CertificationEngine().Run(Input(statuses: [Status("CDM30", DeviceClassId.Cdm, state: "HardwareError"), Status("IDC30", DeviceClassId.Idc, ok: false)]));

        Assert.Equal(CheckOutcome.Fail, Case(run, "CD-001").Outcome);
        Assert.Equal(CheckOutcome.Fail, Case(run, "CR-001").Outcome);
        Assert.True(run.AnyFailure);
    }

    [Fact]
    public void Reports_AreHonestAboutBeingObservationsOnly()
    {
        var input = Input();
        var run = new CertificationEngine().Run(input);

        var md = CertificationEngine.ReportMarkdown(run, input);
        var json = CertificationEngine.ReportJson(run, input);
        var fragment = CertificationEngine.LabFragmentJson(run, "DN", [CertificationEngine.Hash("trace.json", "XfsTrace", [1, 2, 3])]);

        Assert.Contains("not a certification verdict", md, StringComparison.Ordinal);
        Assert.Contains("\"verdictIssued\": false", json, StringComparison.Ordinal);
        Assert.Contains("DN-CD-001", fragment, StringComparison.Ordinal);
        Assert.Contains("explorerObservation", fragment, StringComparison.Ordinal);
        Assert.DoesNotContain("\"outcome\"", fragment, StringComparison.Ordinal); // the lab lead records outcomes
        Assert.Contains("039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81", fragment, StringComparison.Ordinal);
        Assert.StartsWith("caseId,title", CertificationEngine.ReportCsv(run), StringComparison.Ordinal);
        Assert.Contains("GEN-001", CertificationEngine.ResultsMatrixCsv(run), StringComparison.Ordinal);
    }

    [Fact]
    public void Wizards_DeriveStateFromWhatWasDone()
    {
        var empty = Wizards.VendorCertification(null, false, false);
        Assert.Equal(WizardStepState.Pending, empty[0].State);

        var done = Wizards.VendorCertification(Input(), true, true);
        Assert.All(done, s => Assert.Equal(WizardStepState.Done, s.State));

        var dev = Wizards.DeviceValidation(DeviceClassId.Cdm, [Conn("CDM30", DeviceClassId.Cdm)], []);
        Assert.Equal(WizardStepState.Done, dev[0].State);
        Assert.Equal(WizardStepState.Pending, dev[1].State);
        Assert.Equal(WizardStepState.Blocked, dev[2].State);
    }

    [Fact]
    public void DnChecklist_PassesOnAHealthyMachine_AndExplainsEachFailure()
    {
        var reg = new InMemoryXfsRegistry().Set(XfsRegistryViewKind.Wow6432, @"SOFTWARE\Wincor Nixdorf\ProTopas\CurrentVersion", new Dictionary<string, string> { ["Version"] = "1.2/20" });
        var validator = new DnProBaseValidator(reg, new DnProBaseOptions { ExpectedClasses = { } });
        var items = validator.Validate(Env(), [Conn("CDM30", DeviceClassId.Cdm)], [Status("CDM30", DeviceClassId.Cdm)]);

        Assert.Equal(CheckOutcome.Pass, items.Single(i => i.Id == "DN-V01").Outcome);
        Assert.Contains("1.2/20", items.Single(i => i.Id == "DN-V02").Detail, StringComparison.Ordinal);
        Assert.Equal(CheckOutcome.Pass, items.Single(i => i.Id == "DN-V04").Outcome);
        Assert.Equal(CheckOutcome.Fail, items.Single(i => i.Id == "DN-V06").Outcome); // PTR, PIN, SIU not configured in this fake machine
        Assert.Contains("PTR", items.Single(i => i.Id == "DN-V06").Detail, StringComparison.Ordinal);

        var wrong = validator.Validate(Env(vendor: "NCR (APTRA)", is64: true), [], []);
        Assert.Equal(CheckOutcome.Fail, wrong.Single(i => i.Id == "DN-V01").Outcome);
        Assert.Equal(CheckOutcome.Fail, wrong.Single(i => i.Id == "DN-V04").Outcome);
        Assert.Equal(CheckOutcome.Manual, wrong.Single(i => i.Id == "DN-V09").Outcome);
        Assert.Contains("| DN-V01 |", DnProBaseValidator.Markdown(wrong), StringComparison.Ordinal);
    }

    [Fact]
    public void DnChecklist_DoesNotGuessTheProBaseVersion()
    {
        var items = new DnProBaseValidator(new InMemoryXfsRegistry()).Validate(Env(), [], []);
        var v = items.Single(i => i.Id == "DN-V02");
        Assert.Equal(CheckOutcome.Manual, v.Outcome);
        Assert.Contains("unconfirmed", v.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Compatibility_FlagsUnknownStatusAndEventCodes()
    {
        var statuses = new[]
        {
            Status("CDM30", DeviceClassId.Cdm),
            Status("IDC30", DeviceClassId.Idc, signals: "UnrecognizedStatusCode"),
            Status("PTR30", DeviceClassId.Ptr, json: null),
            Status("SIU30", DeviceClassId.Siu, state: "Unknown"),
        };
        var events = new[]
        {
            new ExplorerEvent(1, T0, "CDM30", DeviceClassId.Cdm, ExplorerEventClass.System, XfsSystemEventIds.HardwareError, "WFS_SYSE_HARDWARE_ERROR", "", Severity.Error, 0),
            new ExplorerEvent(2, T0, "CDM30", DeviceClassId.Cdm, ExplorerEventClass.System, 99, "SYSTEM_EVENT_99", "", Severity.Info, 0),
            new ExplorerEvent(3, T0, "CDM30", DeviceClassId.Cdm, ExplorerEventClass.Service, 303, "SERVICE_EVENT_303", "", Severity.Info, 0),
        };

        var report = CompatibilityChecker.Check(statuses, events);

        Assert.False(report.Compatible);
        Assert.Contains(report.Issues, i => i.StartsWith("IDC30: Unknown status code", StringComparison.Ordinal));
        Assert.Contains(report.Issues, i => i.StartsWith("PTR30: The Agent's translator could not decode", StringComparison.Ordinal));
        Assert.Contains(report.Issues, i => i.StartsWith("SIU30: Device state maps to Unknown", StringComparison.Ordinal));
        Assert.Contains(report.Issues, i => i.Contains("SYSTEM_EVENT_99", StringComparison.Ordinal));
        Assert.Equal(4, report.Issues.Count);
        Assert.Equal("HardwareError", report.Events[0].Atm360Kind);
        Assert.Equal("ServiceEvent", report.Events[2].Atm360Kind);
        Assert.Equal<ushort>(0, report.Statuses[0].LeadingWords[0]);
        Assert.Contains("mapping issue", CompatibilityChecker.Markdown(report), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Compatibility_UsesTheAgentsRealTranslator_ToFindAnUnknownCode()
    {
        var fake = new FakeXfsNative();
        fake.Payloads[201] = Payloads.Words(0, 99, 0, 0, 0); // media value 99 is not an IDC media code
        await using var host = new ExplorerXfsHost(fake, new FakePump());
        await host.StartAsync();
        var session = await host.OpenAsync("IDC30", DeviceClassId.Idc);
        var capture = await new StatusReader(new AllReadableProbe()).ReadStatusAsync(session, DeviceClassId.Idc);

        var report = CompatibilityChecker.Check([capture], []);

        Assert.False(report.Compatible);
        Assert.Contains("Unknown status code", report.Statuses[0].Issue, StringComparison.Ordinal);
        Assert.Equal(99, report.Statuses[0].LeadingWords[1]);
    }

    // ---- power tools ----

    [Fact]
    public void HexParser_RoundTripsTheDump_EvenWhenTheAsciiColumnLooksLikeHex()
    {
        var original = new byte[] { 0x41, 0x42, 0x43, 0x44, 0x00, 0xFF, 0x10 };   // ASCII column reads "ABCD...."
        var parsed = HexParser.Parse(Hex.Format(original));
        Assert.Equal(original, parsed);

        var big = Enumerable.Range(0, 40).Select(i => (byte)(0x40 + i)).ToArray();
        Assert.Equal(big, HexParser.Parse(Hex.Format(big)));
        Assert.Equal([0xDE, 0xAD, 0xBE, 0xEF], HexParser.Parse("DE AD BE EF"));
        Assert.Equal([0xDE, 0xAD, 0xBE, 0xEF], HexParser.Parse("deadbeef"));
    }

    [Fact]
    public void BufferInspector_ShowsEveryInterpretation()
    {
        byte[] data = [0x44, 0x4E, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00];
        var v = BufferInspector.At(data, 0);
        Assert.Equal("DN", v.Ascii);
        Assert.Equal(0x4E44, v.U16);
        Assert.Equal(0x4E44u, v.U32);
        Assert.Equal(0x44, v.U8);
        Assert.Throws<ArgumentOutOfRangeException>(() => BufferInspector.At(data, 8));
    }

    [Fact]
    public void StructureInspector_DecodesALayout_AndReportsOutOfRangeFields()
    {
        byte[] data = [0x01, 0x00, 0x02, 0x00, 0x00, 0x00, 0x41, 0x42, 0x00];
        var layout = StructureInspector.ParseLayout("# comment\nflag:u16@0\ncount:u32@2\nname:asciiz@6\nbad:u32@7\nptr:ptr@100\n");

        var fields = StructureInspector.Decode(data, layout);

        Assert.Equal("1", fields[0].Value);
        Assert.Equal("2", fields[1].Value);
        Assert.Equal("AB", fields[2].Value);
        Assert.Equal("(outside the buffer)", fields[3].Value);
        Assert.Equal("(outside the buffer)", fields[4].Value);
        Assert.Throws<FormatException>(() => StructureInspector.ParseLayout("nonsense"));
        Assert.Throws<FormatException>(() => StructureInspector.ParseLayout("a:float@0"));
    }

    [Fact]
    public void WfsResultLayout_MatchesTheFrameworksHeaderOffsets()
    {
        var header = new byte[30 + nint.Size];
        BitConverter.GetBytes(7u).CopyTo(header, 0);
        BitConverter.GetBytes((ushort)5).CopyTo(header, 4);
        BitConverter.GetBytes(-14).CopyTo(header, 22);
        var fields = StructureInspector.Decode(header, StructureInspector.ParseLayout(StructureInspector.WfsResultLayout));

        Assert.Equal("7", fields.Single(f => f.Name == "requestId").Value);
        Assert.Equal("5", fields.Single(f => f.Name == "hService").Value);
        Assert.Equal("-14", fields.Single(f => f.Name == "hResult").Value);
    }

    [Fact]
    public void MemoryInspector_NeverReadsWhatTheProbeDoesNotVouchFor()
    {
        var inspector = new MemoryInspector(new AllReadableProbe());
        Assert.Equal(PointerClass.Null, inspector.Inspect(0).Class);
        Assert.Equal(PointerClass.ImplausiblySmall, inspector.Inspect(0x20).Class);
        Assert.Null(new MemoryInspector(new NullMemoryProbe()).Read(0x7FFF0000, 16));
        Assert.Equal(PointerClass.Unreadable, new MemoryInspector(new NullMemoryProbe()).Inspect(0x7FFF0000).Class);

        var mem = Marshal.AllocHGlobal(64);
        try
        {
            for (var i = 0; i < 64; i++)
            {
                Marshal.WriteByte(mem, i, (byte)i);
            }

            var bytes = inspector.Read((ulong)mem, 1000);
            Assert.Equal(AllReadableProbe.Length, bytes!.Length);
            Assert.Equal(5, bytes[5]);
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
        }
    }

    [Fact]
    public void ErrorDecoder_NamesCodes()
    {
        Assert.True(XfsErrorDecoder.Decode(0).IsSuccess);
        var nf = XfsErrorDecoder.Decode((int)XfsResultCode.ServiceNotFound);
        Assert.Equal("ServiceNotFound", nf.Name);
        Assert.Equal("Configuration", nf.Kind);
        Assert.Equal("Unknown", XfsErrorDecoder.Decode(-90).Name);
    }

    [Fact]
    public void EventReplay_StepsSeeksAndPaces()
    {
        ExplorerEvent E(long seq, int sec) => new(seq, T0.AddSeconds(sec), "CDM30", DeviceClassId.Cdm, ExplorerEventClass.System, 1, "e", "", Severity.Info, 0);
        var replay = new EventReplay([E(3, 10), E(1, 0), E(2, 4)]);

        Assert.Null(replay.Current);
        Assert.Equal(1, replay.StepForward()!.Sequence);
        Assert.Equal(TimeSpan.FromSeconds(2), replay.DelayToNext(2)); // 4 s gap at 2x
        Assert.Equal(2, replay.StepForward()!.Sequence);
        replay.StepBack();
        Assert.Equal(1, replay.Current!.Sequence);
        replay.SeekTo(T0.AddSeconds(5));
        Assert.Equal(2, replay.Position);
        Assert.Equal(2, replay.Seen.Count);
        replay.SeekTo(T0.AddHours(1));
        Assert.Null(replay.StepForward());
        replay.Reset();
        Assert.Equal(0, replay.Position);
    }
}
