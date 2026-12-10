using Atm360.Xfs;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.Diagnostics;
using Atm360.XfsExplorer.TestSupport;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.Tests;

public class ConnectivityTests
{
    private static readonly LogicalServiceInfo Cdm = new("CDM30", DeviceClassId.Cdm, "CDM", "P", null, null, null);
    private static readonly LogicalServiceInfo Idc = new("IDC30", DeviceClassId.Idc, "IDC", "P", null, null, null);

    private static (ConnectivityService Svc, FakeXfsNative Fake, List<ConnectionInfo> Changes) Make()
    {
        var fake = new FakeXfsNative();
        var host = new ExplorerXfsHost(fake, new FakePump());
        var svc = new ConnectivityService(host);
        var changes = new List<ConnectionInfo>();
        svc.StateChanged += (_, i) => changes.Add(i);
        return (svc, fake, changes);
    }

    [Fact]
    public async Task Connect_GoesBusyThenConnected_WithVersions()
    {
        var (svc, _, changes) = Make();
        await using var disposer = svc;

        var info = await svc.ConnectAsync(Cdm);

        Assert.Equal(ConnectionState.Connected, info.State);
        Assert.NotNull(info.ServiceHandle);
        Assert.Equal("3.30", info.ServiceVersion);
        Assert.Equal("3.20", info.SpiVersion);
        Assert.Equal([ConnectionState.Busy, ConnectionState.Connected], changes.Select(c => c.State));
        Assert.NotNull(svc.GetSession("CDM30"));
    }

    [Fact]
    public async Task OpenFailure_IsAnError_WithTheXfsCode()
    {
        var (svc, fake, _) = Make();
        await using var disposer = svc;
        fake.OpenResultByName["IDC30"] = (int)XfsResultCode.ServiceNotFound;

        var info = await svc.ConnectAsync(Idc);

        Assert.Equal(ConnectionState.Error, info.State);
        Assert.Equal((int)XfsResultCode.ServiceNotFound, info.LastResultCode);
        Assert.Null(svc.GetSession("IDC30"));
    }

    [Fact]
    public async Task OpenTimeout_IsDetected()
    {
        var (svc, fake, _) = Make();
        await using var disposer = svc;
        fake.OpenResultByName["CDM30"] = (int)XfsResultCode.Timeout;

        var info = await svc.ConnectAsync(Cdm, TimeSpan.FromSeconds(5));

        Assert.Equal(ConnectionState.Error, info.State);
        Assert.Contains("timed out", info.LastError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StartUpFailure_ExplainsItself_ForEveryService()
    {
        var (svc, fake, _) = Make();
        await using var disposer = svc;
        fake.StartUpResult = (int)XfsResultCode.InternalError;

        var info = await svc.ConnectAsync(Cdm);

        Assert.Equal(ConnectionState.Error, info.State);
        Assert.Contains("WFSStartUp", info.LastError, StringComparison.Ordinal);
        Assert.Equal(0, fake.Count("Open:"));
    }

    [Fact]
    public async Task Disconnect_ClosesTheService()
    {
        var (svc, fake, _) = Make();
        await using var disposer = svc;
        _ = await svc.ConnectAsync(Cdm);

        var info = await svc.DisconnectAsync("CDM30");

        Assert.Equal(ConnectionState.Disconnected, info!.State);
        Assert.Equal(1, fake.Count("Close"));
        Assert.Null(svc.GetSession("CDM30"));
    }

    [Fact]
    public async Task Reconnect_OpensAgain()
    {
        var (svc, fake, _) = Make();
        await using var disposer = svc;
        _ = await svc.ConnectAsync(Cdm);

        var info = await svc.ReconnectAsync(Cdm);

        Assert.Equal(ConnectionState.Connected, info.State);
        Assert.Equal(2, fake.Count("Open:CDM30"));
        Assert.Equal(1, fake.Count("Close"));
    }

    [Fact]
    public async Task UnknownClass_IsAnErrorWithoutTouchingXfs()
    {
        var (svc, fake, _) = Make();
        await using var disposer = svc;

        var info = await svc.ConnectAsync(new LogicalServiceInfo("X", DeviceClassId.Unknown, "ZZZ", "P", null, null, null));

        Assert.Equal(ConnectionState.Error, info.State);
        Assert.Equal(0, fake.Count("StartUp"));
    }
}
