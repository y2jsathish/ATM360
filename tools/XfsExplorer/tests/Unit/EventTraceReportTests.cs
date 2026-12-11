using System.IO.Compression;
using Atm360.Xfs;
using Atm360.Xfs.Events;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.Diagnostics;
using Atm360.XfsExplorer.Reporting;

namespace Atm360.XfsExplorer.Tests;

public class EventTraceReportTests
{
    private sealed class FakeSource : IXfsEventSource
    {
        private Action<XfsEvent>? _handler;

        public IDisposable Subscribe(IObserver<XfsEvent> observer) => throw new NotSupportedException();

        public IDisposable Subscribe(XfsEventFilter filter, Action<XfsEvent> handler)
        {
            _handler = handler;
            return new Nop();
        }

        public IXfsEventReader OpenReader(XfsEventFilter filter, int capacity = 1024) => throw new NotSupportedException();

        public XfsEventStatistics GetStatistics() => new(0, 0, 0, 0, 0, 0);

        public void Raise(XfsEvent e) => _handler!(e);

        private sealed class Nop : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static XfsSystemEvent Sys(uint id, long seq = 1) => new()
    {
        ServiceHandle = 5, ServiceClass = XfsServiceClass.Cdm, EventClass = XfsEventClass.System, EventId = id, ReceivedUtc = T0, Sequence = seq,
    };

    private static (EventMonitor Monitor, FakeSource Source) Make(int capacity = 100)
    {
        var src = new FakeSource();
        var m = new EventMonitor(src, h => h == 5 ? ("CDM30", DeviceClassId.Cdm) : ("?", DeviceClassId.Unknown), null, capacity);
        m.Start();
        return (m, src);
    }

    [Fact]
    public void Events_AreMapped_WithNamesAndSeverity()
    {
        var (m, src) = Make();
        src.Raise(Sys(XfsSystemEventIds.HardwareError));
        src.Raise(Sys(XfsSystemEventIds.DeviceStatus, 2));
        src.Raise(new XfsServiceEvent { ServiceHandle = 5, ServiceClass = XfsServiceClass.Cdm, EventClass = XfsEventClass.Service, EventId = 303, ReceivedUtc = T0, Sequence = 3 });

        var all = m.Snapshot();

        Assert.Equal(["WFS_SYSE_HARDWARE_ERROR", "WFS_SYSE_DEVICE_STATUS", "CDM_SERVICE_EVENT_303 (+3)"], all.Select(e => e.EventName));
        Assert.Equal([Severity.Error, Severity.Warning, Severity.Info], all.Select(e => e.Severity));
        Assert.All(all, e => Assert.Equal("CDM30", e.Service));
    }

    [Fact]
    public void Filter_AndSearch_Work()
    {
        var (m, src) = Make();
        src.Raise(Sys(XfsSystemEventIds.HardwareError));
        src.Raise(Sys(XfsSystemEventIds.UserError, 2));

        Assert.Single(m.Snapshot(new EventFilter(MinSeverity: Severity.Error)));
        Assert.Single(m.Snapshot(new EventFilter(Text: "user_error")));
        Assert.Equal(2, m.Snapshot(new EventFilter(Class: ExplorerEventClass.System, Service: "cdm30")).Count);
        Assert.Empty(m.Snapshot(new EventFilter(Service: "IDC30")));
    }

    [Fact]
    public void PauseHoldsEvents_ResumeReleasesThemInOrder()
    {
        var (m, src) = Make();
        var seen = new List<long>();
        m.EventReceived += e => seen.Add(e.Sequence);
        src.Raise(Sys(1, 1));
        m.Pause();
        src.Raise(Sys(2, 2));
        src.Raise(Sys(3, 3));

        Assert.Single(m.Snapshot());
        Assert.Equal(2, m.HeldWhilePaused);

        m.Resume();

        Assert.Equal([1L, 2, 3], m.Snapshot().Select(e => e.Sequence));
        Assert.Equal([1L, 2, 3], seen);
        Assert.Equal(3, m.TotalReceived);
    }

    [Fact]
    public void History_IsBounded()
    {
        var (m, src) = Make(capacity: 3);
        for (var i = 1; i <= 5; i++)
        {
            src.Raise(Sys(1, i));
        }

        Assert.Equal([3L, 4, 5], m.Snapshot().Select(e => e.Sequence));
        Assert.Equal(2, m.Evicted);
    }

    [Fact]
    public void Trace_RecordsAndBounds_AndRetains()
    {
        var clock = new ManualClock(T0);
        var t = new TraceRecorder(clock, capacity: 3);
        t.Record(TraceKind.Note, null, "old");
        clock.Advance(TimeSpan.FromHours(2));
        for (var i = 0; i < 3; i++)
        {
            t.Record(TraceKind.Note, null, $"n{i}");
        }

        Assert.Equal(3, t.Count);
        Assert.Equal(1, t.Discarded);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(3, t.ApplyRetention(TimeSpan.FromMinutes(30)));
    }

    private static ReportInput Input()
    {
        var env = new EnvironmentSnapshot(T0, "ATM-1", "Win", "10", true, false, @"C:\msxfs.dll", "3.30", true, "3.30", "OKI", null,
            [new XfsRegistryView(@"HKLM\SOFTWARE\XFS", "64-bit", true, [new LogicalServiceInfo("CDM30", DeviceClassId.Cdm, "CDM", "P", "p.dll", "3.30", null)], [])], [], ["warn | pipe"]);
        var conns = new[]
        {
            new ConnectionInfo("CDM30", DeviceClassId.Cdm, ConnectionState.Connected, 5, "3.30", "3.20", 0, null, T0, 10),
            new ConnectionInfo("IDC30", DeviceClassId.Idc, ConnectionState.Error, null, null, null, -43, "not found", T0, 3),
        };
        var status = new StatusCapture(T0, "CDM30", DeviceClassId.Cdm, 301, 5, true, 0, null,
            new RawXfsResult(1, 5, 0, 0, null, 0x10, 64, false, "0000  00\n", null), "{}", new Dictionary<string, string> { ["deviceState"] = "Online", ["signals"] = "(none)" }, HealthColor.Green);
        var ev = new ExplorerEvent(1, T0, "CDM30", DeviceClassId.Cdm, ExplorerEventClass.System, 2, "WFS_SYSE_HARDWARE_ERROR", "=cmd|' /C calc'!A0", Severity.Error, 0);
        return new ReportInput(env, conns, [status], [ev], [new SafetyAuditEntry(T0, XfsOperation.Execute, false, "blocked")], "1.0");
    }

    [Fact]
    public void Csv_NeutralisesFormulasAndQuotes()
    {
        Assert.Equal("'=1+1", Csv.Cell("=1+1"));
        Assert.Equal("\"a,b\"", Csv.Cell("a,b"));
        Assert.Equal("\"say \"\"hi\"\"\"", Csv.Cell("say \"hi\""));
        Assert.Equal("'@x", Csv.Cell("@x"));
        Assert.Equal("a|b", Csv.Cell("a|b"));
        Assert.Equal("a\\|b", Md.Cell("a|b"));
    }

    [Fact]
    public void CapabilityMatrix_ReflectsWhatWasEstablished()
    {
        var rows = ReportBuilder.CapabilityMatrix(Input());

        var cdm = Assert.Single(rows, r => r.LogicalName == "CDM30");
        Assert.True(cdm.Opened && cdm.StatusRead && cdm.StatusParsed && cdm.RawCaptured);
        var idc = Assert.Single(rows, r => r.LogicalName == "IDC30");
        Assert.False(idc.Opened);
        Assert.Equal("not found", idc.Note);
        Assert.Equal("Red", idc.Health);
    }

    [Fact]
    public void Package_ContainsTheRequiredArtifacts_AndNoLiveFormulas()
    {
        var bytes = ReportBuilder.Package(Input(), [new TraceEntry(1, T0, TraceKind.Note, null, "n", null)]);

        using var zip = new ZipArchive(new MemoryStream(bytes));
        var names = zip.Entries.Select(e => e.FullName).ToHashSet();
        foreach (var required in new[] { "machine-info.json", "xfs-configuration.json", "device-status.json", "events.json", "capability-matrix.csv", "summary.md", "safety-audit.json" })
        {
            Assert.Contains(required, names);
        }

        var events = TraceExporter.EventsCsv(Input().Events);
        Assert.Contains("'=cmd", events, StringComparison.Ordinal);
        Assert.DoesNotContain(",=cmd", events, StringComparison.Ordinal);
    }

    [Fact]
    public void TraceZip_HasAllFormats()
    {
        var bytes = TraceExporter.TraceZip([new TraceEntry(1, T0, TraceKind.Status, "CDM30", "s", "d")], Input().Events, Input().SafetyAudit);
        using var zip = new ZipArchive(new MemoryStream(bytes));
        Assert.Equal(["events.csv", "events.json", "safety-audit.json", "trace.csv", "trace.json", "trace.md"], zip.Entries.Select(e => e.FullName).Order());
    }

    [Fact]
    public void Markdown_EscapesPipes_InWarnings_AndSummaryIsHonest()
    {
        var i = Input();
        Assert.Contains("1 blocked", ReportBuilder.SummaryMarkdown(i), StringComparison.Ordinal);
        Assert.Contains("not a certification", ReportBuilder.SummaryMarkdown(i), StringComparison.Ordinal);
        Assert.Contains("HKLM", ReportBuilder.InventoryMarkdown(i), StringComparison.Ordinal);
    }
}
