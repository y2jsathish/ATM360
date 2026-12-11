using Atm360.Xfs.Platform.Registry;
using System.IO.Compression;
using Atm360.Xfs;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.Diagnostics;
using Atm360.XfsExplorer.Diagnostics.Certification;
using Atm360.XfsExplorer.Storage;
using Atm360.XfsExplorer.TestSupport;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.IntegrationTests;

public class SessionTests
{
    private static (ExplorerSession Session, FakeXfsNative Fake) Make()
    {
        var registry = new InMemoryXfsRegistry();
        registry.Set(XfsRegistryViewKind.Wow6432, @"SOFTWARE\XFS\LOGICAL_SERVICES\CDM30", new Dictionary<string, string> { ["class"] = "CDM", ["provider"] = "DN_CDM" });
        registry.Set(XfsRegistryViewKind.Wow6432, @"SOFTWARE\XFS\LOGICAL_SERVICES\IDC30", new Dictionary<string, string> { ["class"] = "IDC", ["provider"] = "DN_IDC" });
        registry.Set(XfsRegistryViewKind.Wow6432, @"SOFTWARE\XFS\SERVICE_PROVIDERS\DN_CDM", new Dictionary<string, string> { ["dllname"] = "dn_cdm.dll", ["vendor_name"] = "Diebold Nixdorf", ["version"] = "3.30" });
        var fake = new FakeXfsNative();
        fake.Payloads[201] = Payloads.Words(0, 1, 0, 0, 0);
        fake.Payloads[301] = Payloads.Words(0, 0, 0, 0, 0, 0, 0, 0);
        var host = new ExplorerXfsHost(fake, new FakePump());
        var session = new ExplorerSession(host, registry, new PhysicalFileProbe(), new ProcessModuleLister(), ExplorerStore.InMemory(),
            new MachineFacts("ATM-9", "Windows", "10", true, false, "/sys", null), null, new AllReadableProbe());
        return (session, fake);
    }

    [Fact]
    public async Task ManualService_IsConnectableAndSurvivesRecapture_AndRejectsBadNames()
    {
        var (session, fake) = Make();
        await using var disposer = session;
        fake.Payloads[301] = Payloads.Words(0, 0, 0, 0, 0, 0, 0, 0);

        _ = session.CaptureEnvironment();
        _ = session.AddManualService("DN_CdmRm4V", DeviceClassId.Cdm);
        _ = session.CaptureEnvironment();

        Assert.Contains(session.Services, s => s.LogicalName == "DN_CdmRm4V" && s.DeviceClass == DeviceClassId.Cdm);
        var info = await session.ConnectAsync("DN_CdmRm4V");
        Assert.Equal(ConnectionState.Connected, info.State);
        _ = Assert.Throws<ArgumentException>(() => session.AddManualService("  ", DeviceClassId.Cdm));
        _ = Assert.Throws<ArgumentException>(() => session.AddManualService("bad\nname", DeviceClassId.Cdm));
    }

    [Fact]
    public async Task Open_RetriesWithSwappedVersionWords_OnVersionError_ButNotOnOtherErrors()
    {
        var (session, fake) = Make();
        await using var disposer = session;
        fake.RejectDefaultVersionEncoding = true;
        fake.OpenResultByName["IDC30"] = -43;
        _ = session.CaptureEnvironment();

        var cdm = await session.ConnectAsync("CDM30");
        var idc = await session.ConnectAsync("IDC30");

        Assert.Equal(ConnectionState.Connected, cdm.State);
        Assert.Contains("words swapped", session.Host.NegotiatedVersions["CDM30"], StringComparison.Ordinal);
        Assert.Equal(ConnectionState.Error, idc.State);
        Assert.Equal(-43, idc.LastResultCode);
        Assert.Equal(1, fake.Count("Open:IDC30"));
        // the machine is Diebold Nixdorf: the DN profile tries the swapped words first, so no -47 round trip is needed
        Assert.Equal(1, fake.Count("Open:CDM30"));
    }

    [Fact]
    public async Task Open_WithTheGenericProfile_FallsBackToSwappedWordsAfterAVersionError()
    {
        var (session, fake) = Make();
        await using var disposer = session;
        fake.RejectDefaultVersionEncoding = true;
        _ = session.CaptureEnvironment();
        session.Host.Profile = Atm360.Xfs.Platform.Profiles.XfsVendorProfiles.Generic;

        await session.ConnectAsync("CDM30");

        Assert.Contains("words swapped", session.Host.NegotiatedVersions["CDM30"], StringComparison.Ordinal);
        Assert.Equal(2, fake.Count("Open:CDM30"));
    }

    [Fact]
    public async Task OnDieboldMachines_CardReaderMediaWord2_IsCardPresent_NotAJam()
    {
        var (session, fake) = Make();
        await using var disposer = session;
        fake.Payloads[201] = Payloads.Words(0, 2, 2, 1, 0);

        _ = session.CaptureEnvironment();
        _ = await session.ConnectAsync("IDC30");
        await session.ReadAllStatusAsync();

        var capture = session.Statuses.Last(s => s.LogicalName == "IDC30");
        Assert.DoesNotContain("MediaJam", capture.Fields["signals"], StringComparison.Ordinal);
        Assert.DoesNotContain("RetainBinFull", capture.Fields["signals"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Watch_PublishesABaseline_ThenOnlyRealChanges_AndStopsCleanly()
    {
        var (session, fake) = Make();
        await using var disposer = session;
        fake.Payloads[201] = Payloads.Words(0, 1, 2, 0, 0); // dip reader, no card (DN: media 1)
        _ = session.CaptureEnvironment();
        _ = await session.ConnectAsync("IDC30");
        var seen = new List<ExplorerEvent>();
        session.Events.EventReceived += e => { lock (seen) { seen.Add(e); } };

        session.StartWatch(TimeSpan.FromMilliseconds(30));
        Assert.True(await WaitFor(() => Count(seen) >= 1));
        await Task.Delay(200); // several unchanged polls
        Assert.Equal(1, Count(seen));
        Assert.Equal("STATUS_BASELINE", seen[0].EventName);

        fake.Payloads[201] = Payloads.Words(0, 2, 2, 0, 0); // card inserted: media 2
        Assert.True(await WaitFor(() => Count(seen) >= 2));
        var change = seen[1];
        Assert.Equal("STATUS_CHANGE", change.EventName);
        Assert.Contains("Media", change.Data, StringComparison.Ordinal);

        session.StopWatch();
        Assert.False(session.Watching);
        var after = Count(seen);
        fake.Payloads[201] = Payloads.Words(0, 1, 2, 0, 0);
        await Task.Delay(200);
        Assert.Equal(after, Count(seen));

        static int Count(List<ExplorerEvent> l) { lock (l) { return l.Count; } }
        static async Task<bool> WaitFor(Func<bool> c)
        {
            for (var i = 0; i < 100 && !c(); i++)
            {
                await Task.Delay(30);
            }

            return c();
        }
    }

    [Fact]
    public async Task WholeVisit_Capture_Connect_Read_Certify_Export()
    {
        var (session, fake) = Make();
        await using var disposer = session;
        session.Lab = new LabEnvironmentInput("DN 200", "1.0", "1.0.0", "DN");

        var env = session.CaptureEnvironment();
        Assert.Equal("Diebold Nixdorf (ProBase)", env.DetectedVendor);
        await session.ConnectAllAsync();
        await session.ReadAllStatusAsync();
        await session.StartEventsAsync("CDM30");
        var run = session.RunCertification();

        Assert.Equal(2, session.Connectivity.Connections.Count(c => c.State == ConnectionState.Connected));
        Assert.Equal(1, fake.Count("Register"));
        Assert.True(session.Statuses.Count >= 2);
        Assert.Equal(CheckOutcome.Pass, run.Results.Single(r => r.CaseId == "GEN-002").Outcome);
        Assert.Equal(CheckOutcome.Pass, run.Results.Single(r => r.CaseId == "CR-001").Outcome);
        Assert.True(session.Store.Count("status_captures", session.SessionId) >= 2);
        Assert.True(session.Trace.Count > 5);
        Assert.Equal(session.Trace.Count, session.Store.Count("trace_entries", session.SessionId));
        Assert.Equal(run.Results.Count, session.Store.Count("cert_results", session.SessionId));

        var folder = Path.Combine(Path.GetTempPath(), "xfsexp-" + Guid.NewGuid().ToString("N"));
        try
        {
            var files = session.Export(folder);
            var names = files.Select(f => Path.GetFileName(f.Path)).ToHashSet();
            foreach (var required in new[] { "XfsExplorerPackage.zip", "XfsTrace.zip", "CertificationReport.md", "CertificationReport.json", "CertificationReport.csv", "DnProBaseChecklist.md", "CompatibilityReport.md", "LabFragment.json", "CapabilityMatrix.csv" })
            {
                Assert.Contains(required, names);
            }

            using var zip = ZipFile.OpenRead(Path.Combine(folder, "XfsExplorerPackage.zip"));
            Assert.Contains(zip.Entries, e => e.FullName == "device-status.json");
            Assert.Contains("DN-CR-001", File.ReadAllText(Path.Combine(folder, "LabFragment.json")), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, true);
        }

        Assert.Equal(0, fake.ExecuteCalls);
        Assert.Equal(0, session.Host.Audit.DeniedCount);
    }

    [Fact]
    public async Task ReadingAnUnconnectedService_IsRefused()
    {
        var (session, _unused) = Make();
        await using var disposer = session;
        _ = session.CaptureEnvironment();

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ReadStatusAsync("CDM30"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ConnectAsync("NOPE"));
    }
}
