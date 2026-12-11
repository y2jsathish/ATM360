using Atm360.Devices;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.TestSupport;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.Tests;

public class StatusTests
{
    [Fact]
    public void Categories_FollowClassTimes100()
    {
        Assert.Equal(301u, DeviceClasses.StatusCategory(DeviceClassId.Cdm));
        Assert.Equal(302u, DeviceClasses.CapabilitiesCategory(DeviceClassId.Cdm));
        Assert.Equal(201u, DeviceClasses.StatusCategory(DeviceClassId.Idc));
        Assert.Equal(801u, DeviceClasses.StatusCategory(DeviceClassId.Siu));
    }

    [Theory]
    [InlineData("CDM", DeviceClassId.Cdm)]
    [InlineData("cdm30", DeviceClassId.Cdm)]
    [InlineData("IDC", DeviceClassId.Idc)]
    [InlineData("PTR", DeviceClassId.Ptr)]
    [InlineData("nonsense", DeviceClassId.Unknown)]
    [InlineData("", DeviceClassId.Unknown)]
    public void ClassParsing(string text, DeviceClassId expected) => Assert.Equal(expected, DeviceClasses.Parse(text));

    [Fact]
    public async Task IdcStatus_IsCapturedRawAndParsed()
    {
        var fake = new FakeXfsNative();
        fake.Payloads[201] = Payloads.Words(0, 1, 0, 0, 3);   // online, no media, retain ok, security, 3 cards
        await using var host = new ExplorerXfsHost(fake, new FakePump());
        await host.StartAsync();
        var session = await host.OpenAsync("IDC30", DeviceClassId.Idc);
        var reader = new StatusReader(new AllReadableProbe());

        var capture = await reader.ReadStatusAsync(session, DeviceClassId.Idc);

        Assert.True(capture.Success);
        Assert.Equal(HealthColor.Green, capture.Health);
        Assert.NotNull(capture.Raw);
        Assert.StartsWith("0000  00 00 01 00", capture.Raw!.BufferHex, StringComparison.Ordinal);
        Assert.Equal(AllReadableProbe.Length, capture.Raw.BufferBytesCaptured);
        Assert.False(capture.Raw.BufferTruncated);
        Assert.Equal("Online", capture.Fields["deviceState"]);
        Assert.Contains("\"RetainedCards\": 3", capture.ParsedJson, StringComparison.Ordinal);
        Assert.Equal(0, fake.Outstanding); // the WFSRESULT was freed
    }

    [Fact]
    public async Task HardwareError_IsRed()
    {
        var fake = new FakeXfsNative();
        fake.Payloads[201] = Payloads.Words(4, 0, 0, 0, 0);
        await using var host = new ExplorerXfsHost(fake, new FakePump());
        await host.StartAsync();
        var session = await host.OpenAsync("IDC30", DeviceClassId.Idc);

        var capture = await new StatusReader(new AllReadableProbe()).ReadStatusAsync(session, DeviceClassId.Idc);

        Assert.Equal(HealthColor.Red, capture.Health);
        Assert.Equal("HardwareError", capture.Fields["deviceState"]);
    }

    [Fact]
    public async Task WithoutAMemoryProbe_RawBytesAreNotRead_ButParsingStillWorks()
    {
        var fake = new FakeXfsNative();
        fake.Payloads[201] = Payloads.Words(0, 0, 0, 0, 0);
        await using var host = new ExplorerXfsHost(fake, new FakePump());
        await host.StartAsync();
        var session = await host.OpenAsync("IDC30", DeviceClassId.Idc);

        var capture = await new StatusReader(new NullMemoryProbe()).ReadStatusAsync(session, DeviceClassId.Idc);

        Assert.True(capture.Success);
        Assert.Equal(string.Empty, capture.Raw!.BufferHex);
        Assert.Contains("not captured", capture.Raw.BufferNote, StringComparison.Ordinal);
        Assert.NotNull(capture.ParsedJson);
    }

    [Fact]
    public async Task XfsError_IsReportedNotThrown()
    {
        var fake = new FakeXfsNative();
        fake.GetInfoErrors[201] = -14; // WFS_ERR_HARDWARE_ERROR
        await using var host = new ExplorerXfsHost(fake, new FakePump());
        await host.StartAsync();
        var session = await host.OpenAsync("IDC30", DeviceClassId.Idc);

        var capture = await new StatusReader(new AllReadableProbe()).ReadStatusAsync(session, DeviceClassId.Idc);

        Assert.False(capture.Success);
        Assert.Equal(-14, capture.ResultCode);
        Assert.Equal(HealthColor.Red, capture.Health);
        Assert.Contains("WFSGetInfo", capture.ErrorText ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ClassWithoutTranslator_StillCapturesRawBytes()
    {
        var fake = new FakeXfsNative();
        fake.Payloads[1001] = Payloads.Words(1, 2, 3);
        await using var host = new ExplorerXfsHost(fake, new FakePump());
        await host.StartAsync();
        var session = await host.OpenAsync("CAM30", DeviceClassId.Cam);

        var capture = await new StatusReader(new AllReadableProbe()).ReadStatusAsync(session, DeviceClassId.Cam);

        Assert.True(capture.Success);
        Assert.Null(capture.ParsedJson);
        Assert.Equal(HealthColor.Gray, capture.Health);
        Assert.NotEmpty(capture.Raw!.BufferHex);
    }

    [Fact]
    public void RegionProbe_WalksContiguousReadableRegions_AndStopsAtGaps()
    {
        var regions = new FakeRegions(
            new MemoryRegion(0x1000, 0x1000, true), new MemoryRegion(0x2000, 0x1000, true), new MemoryRegion(0x3000, 0x1000, false));
        var probe = new RegionMemoryProbe(regions);

        Assert.Equal(0x2000 - 0x10, probe.ReadableBytes(0x1010, 1_000_000)); // two regions, starting 0x10 in
        Assert.Equal(100, probe.ReadableBytes(0x1010, 100));                // capped at max
        Assert.Equal(0, probe.ReadableBytes(0x3000, 10));                   // unreadable
        Assert.Equal(0, probe.ReadableBytes(0x9000, 10));                   // unmapped
        Assert.Equal(0, probe.ReadableBytes(0, 10));                        // null
    }

    [Fact]
    public void HexFormat_IsStable()
    {
        var text = Hex.Format([0x41, 0x42, 0x00, 0xFF]);
        Assert.Equal("0000  41 42 00 FF                                      AB..\n", text);
    }

    [Theory]
    [InlineData(ConnectionState.Connected, HealthColor.Green)]
    [InlineData(ConnectionState.Busy, HealthColor.Amber)]
    [InlineData(ConnectionState.Error, HealthColor.Red)]
    [InlineData(ConnectionState.Disconnected, HealthColor.Gray)]
    [InlineData(ConnectionState.Unknown, HealthColor.Gray)]
    public void StateColors_MapAsSpecified(ConnectionState state, HealthColor color) => Assert.Equal(color, StateColors.For(state));

    [Fact]
    public void WindowsProbe_SeesRealManagedMemoryAsReadable()
    {
        // Runs only on Windows: a wrong MEMORY_BASIC_INFORMATION layout (as on x86 before) made every address look unreadable.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var data = new byte[64];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(data, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            var readable = new RegionMemoryProbe(new WindowsRegionQuery()).ReadableBytes(handle.AddrOfPinnedObject(), 64);

            Assert.Equal(64, readable);
            Assert.Equal(0, new RegionMemoryProbe(new WindowsRegionQuery()).ReadableBytes(0x10, 64));
        }
        finally
        {
            handle.Free();
        }
    }

    private sealed class FakeRegions(params MemoryRegion[] regions) : IRegionQuery
    {
        public bool TryQuery(nint address, out MemoryRegion region)
        {
            foreach (var r in regions)
            {
                if (address >= r.BaseAddress && address < r.BaseAddress + (nint)r.Size)
                {
                    region = r;
                    return true;
                }
            }

            region = default;
            return false;
        }
    }
}
