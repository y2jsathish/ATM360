using Atm360.Xfs.Platform.Registry;
using Atm360.Xfs.Native;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.Diagnostics;
using Atm360.XfsExplorer.Storage;
using Atm360.XfsExplorer.TestSupport;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.IntegrationTests;

/// <summary>Registry -> discovery -> connect -> status -> SQLite, over the fake XFS manager. Proves the layers fit together; says nothing about a real ATM.</summary>
public class EndToEndTests
{
    [Fact]
    public async Task FullVisit_DiscoverConnectReadStore()
    {
        var registry = new InMemoryXfsRegistry();
        registry.Set(XfsRegistryViewKind.Wow6432, @"SOFTWARE\XFS\LOGICAL_SERVICES\IDC30", new Dictionary<string, string> { ["class"] = "IDC", ["provider"] = "P1" });
        registry.Set(XfsRegistryViewKind.Wow6432, @"SOFTWARE\XFS\LOGICAL_SERVICES\CAM30", new Dictionary<string, string> { ["class"] = "CAM", ["provider"] = "P2" });
        registry.Set(XfsRegistryViewKind.Wow6432, @"SOFTWARE\XFS\SERVICE_PROVIDERS\P1", new Dictionary<string, string> { ["dllname"] = "p1.dll", ["vendor_name"] = "Hyosung" });

        var fake = new FakeXfsNative();
        fake.Payloads[201] = Payloads.Words(0, 0, 0, 0, 1);
        fake.OpenResultByName["CAM30"] = -43; // service not found
        await using var host = new ExplorerXfsHost(fake, new FakePump());
        await using var connectivity = new ConnectivityService(host);
        using var store = ExplorerStore.InMemory();
        var reader = new StatusReader(new AllReadableProbe());

        var snapshot = new EnvironmentDiscovery(registry, new PhysicalFileProbe(), new ProcessModuleLister(),
            new MachineFacts("ATM-7", "Windows", "10", true, false, "/sys", null)).Capture();
        var session = store.StartSession(snapshot.MachineName, "test", DateTimeOffset.UtcNow);
        store.SaveSnapshot(session, snapshot);
        Assert.Equal("Hyosung", snapshot.DetectedVendor);

        foreach (var svc in EnvironmentDiscovery.LogicalServices(snapshot))
        {
            var info = await connectivity.ConnectAsync(svc);
            store.SaveConnection(session, info);
            if (info.State == ConnectionState.Connected)
            {
                store.SaveStatus(session, await reader.ReadStatusAsync(connectivity.GetSession(svc.LogicalName)!, svc.DeviceClass));
            }
        }

        Assert.Equal(2, store.Count("connections", session));
        var status = Assert.Single(store.Statuses(session));
        Assert.Equal("IDC30", status.LogicalName);
        Assert.Equal("Green", status.Health);
        Assert.Equal(ConnectionState.Error, connectivity.Get("CAM30")!.State);
        Assert.Equal(0, host.Audit.DeniedCount);
        Assert.Equal(0, fake.ExecuteCalls);
        Assert.Equal(0, fake.Outstanding);
    }

    [Fact]
    public async Task AnAttemptToExecute_IsDeniedAndAudited_EvenThroughTheManager()
    {
        var fake = new FakeXfsNative();
        await using var host = new ExplorerXfsHost(fake, new FakePump());

        Assert.Throws<ReadOnlyViolationException>(() => host.Native.AsyncExecute(1, 301, 0, 100, 0, out _));

        Assert.Equal(1, host.Audit.DeniedCount);
        Assert.Equal(0, fake.ExecuteCalls);
    }

    /// <summary>Runs only where a real msxfs.dll can be loaded (a Windows ATM, or a PC with a vendor XFS SDK). Skipped elsewhere.</summary>
    [Fact]
    public async Task RealXfsManager_WhenPresent_HostIsReadOnly_NoOpElsewhere()
    {
        if (!OperatingSystem.IsWindows() || !XfsLibraryResolver.IsAvailable())
        {
            return; // no real XFS manager on this machine: nothing to verify here
        }

        await using var host = ExplorerXfsHost.CreateForWindows();
        Assert.IsType<ReadOnlyNativeApi>(host.Native);
    }
}
