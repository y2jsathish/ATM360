using System.Runtime.InteropServices;
using Atm360.Xfs;
using Atm360.XfsExplorer.Core;
using Atm360.Xfs.Events;
using Atm360.Xfs.Native;
using Atm360.XfsExplorer.Diagnostics;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.Tests;

public class EventCaptureTests
{
    private sealed class AllReadable : IMemoryProbe
    {
        public int ReadableBytes(nint address, int max) => max;
    }

    private sealed class Limited(int bytes) : IMemoryProbe
    {
        public int ReadableBytes(nint address, int max) => Math.Min(bytes, max);
    }

    /// <summary>A WFSRESULT with the event id and buffer set; the payload is followed by padding so a probe that allows more is still safe.</summary>
    private static (nint Result, nint Payload) MakeResult(uint eventId, byte[] payload)
    {
        var result = Marshal.AllocHGlobal(64);
        for (var i = 0; i < 64; i++)
        {
            Marshal.WriteByte(result, i, 0);
        }

        var buffer = Marshal.AllocHGlobal(RawEventDecoder.MaxBytes);
        for (var i = 0; i < RawEventDecoder.MaxBytes; i++)
        {
            Marshal.WriteByte(buffer, i, 0);
        }

        Marshal.Copy(payload, 0, buffer, payload.Length);
        Marshal.WriteInt16(result, XfsResultView.OffsetServiceHandle, 7);
        Marshal.WriteInt32(result, XfsResultView.OffsetCommandOrEventId, unchecked((int)eventId));
        Marshal.WriteIntPtr(result, XfsResultView.OffsetBuffer, buffer);
        return (result, buffer);
    }

    [Fact]
    public void RawDecoder_KeepsTheBytesTheProviderWrote_AndTheEventId()
    {
        var (result, buffer) = MakeResult(202, [0x01, 0x00, 0xAB, 0xCD]);
        try
        {
            var view = new XfsResultView(result);
            var payload = Assert.IsType<RawEventPayload>(RawEventDecoder.Decode(in view, new Limited(4)));
            Assert.Equal(202u, payload.EventId);
            Assert.Equal((ushort)7, payload.ServiceHandle);
            Assert.Equal(4, payload.Bytes);
            Assert.Equal("01 00 AB CD", payload.Hex);
            Assert.Null(payload.Note);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(result);
        }
    }

    [Fact]
    public void RawDecoder_ExplainsAnEmptyPayload_AndAnUnreadableOne()
    {
        var (result, buffer) = MakeResult(5, [1]);
        try
        {
            var view = new XfsResultView(result);
            var unreadable = Assert.IsType<RawEventPayload>(RawEventDecoder.Decode(in view, new NullMemoryProbe()));
            Assert.Equal(0, unreadable.Bytes);
            Assert.Contains("not captured", unreadable.Note, StringComparison.Ordinal);

            Marshal.WriteIntPtr(result, XfsResultView.OffsetBuffer, 0);
            var none = Assert.IsType<RawEventPayload>(RawEventDecoder.Decode(in view, new AllReadable()));
            Assert.Contains("no payload", none.Note, StringComparison.Ordinal);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(result);
        }
    }

    [Fact]
    public void RawDecoder_ReadsTheDeviceStatusSystemEvent_Layout()
    {
        var physical = Marshal.StringToHGlobalAnsi("DN_CdmRm4V");
        var workstation = Marshal.StringToHGlobalAnsi("ADB0XXXX");
        var payload = new byte[2 * nint.Size + 4];
        BitConverter.GetBytes((long)physical).AsSpan(0, nint.Size).CopyTo(payload);
        BitConverter.GetBytes((long)workstation).AsSpan(0, nint.Size).CopyTo(payload.AsSpan(nint.Size));
        BitConverter.GetBytes(1).CopyTo(payload, 2 * nint.Size);
        var (result, buffer) = MakeResult(XfsSystemEventIds.DeviceStatus, payload);
        try
        {
            var view = new XfsResultView(result);
            var p = Assert.IsType<RawEventPayload>(RawEventDecoder.Decode(in view, new AllReadable()));
            Assert.Contains("state Offline (1)", p.Interpreted, StringComparison.Ordinal);
            Assert.Contains("DN_CdmRm4V", p.Interpreted, StringComparison.Ordinal);
            Assert.Contains("ADB0XXXX", p.Interpreted, StringComparison.Ordinal);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(result);
            Marshal.FreeHGlobal(physical);
            Marshal.FreeHGlobal(workstation);
        }
    }

    [Fact]
    public void Registry_UsesTheFallback_OnlyWhenNoSpecificDecoderMatches()
    {
        var (result, buffer) = MakeResult(9, [1]);
        try
        {
            var registry = new XfsEventDecoderRegistry();
            registry.SetFallback((scoped in XfsResultView _) => "fallback");
            registry.Register(XfsServiceClass.Idc, XfsEventClass.Service, 9, (scoped in XfsResultView _) => "specific");
            var view = new XfsResultView(result);

            Assert.True(registry.TryDecode(XfsServiceClass.Idc, XfsEventClass.Service, 9, in view, out var a));
            Assert.Equal("specific", a);
            Assert.True(registry.TryDecode(XfsServiceClass.Siu, XfsEventClass.Service, 9, in view, out var b));
            Assert.Equal("fallback", b);

            registry.SetFallback(null);
            Assert.False(registry.TryDecode(XfsServiceClass.Siu, XfsEventClass.Service, 9, in view, out var c));
            Assert.Null(c);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(result);
        }
    }

    [Fact]
    public void Inspector_ShowsHandleEventIdAndPayload_OfAnUnknownMessage_OnlyWhenMemoryIsReadable()
    {
        var (result, buffer) = MakeResult(55, [0xDE, 0xAD, 0xBE, 0xEF]);
        try
        {
            var d = UnrecognisedMessageInspector.Describe(new XfsWindowMessage(0x400 + 21, 3, result), new AllReadable(), DateTimeOffset.UnixEpoch);
            Assert.Equal(XfsDiagnosticKind.UnrecognisedMessage, d.Kind);
            Assert.Equal((ushort)7, d.ServiceHandle);
            Assert.Contains("WM_USER+21", d.Detail, StringComparison.Ordinal);
            Assert.Contains("eventId=55", d.Detail, StringComparison.Ordinal);
            Assert.Contains("DEADBEEF", d.Detail, StringComparison.Ordinal);

            var blind = UnrecognisedMessageInspector.Describe(new XfsWindowMessage(0x400 + 21, 3, result), new NullMemoryProbe(), DateTimeOffset.UnixEpoch);
            Assert.Contains("not readable", blind.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("DEADBEEF", blind.Detail, StringComparison.Ordinal);

            var none = UnrecognisedMessageInspector.Describe(new XfsWindowMessage(0x400 + 22, 0, 0), new AllReadable(), DateTimeOffset.UnixEpoch);
            Assert.Contains("null", none.Detail, StringComparison.Ordinal);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(result);
        }
    }

    [Fact]
    public void StatusChangeDetector_ReadsTheCashUnitList_SoACountOrStateChangeIsADiff()
    {
        static StatusCapture Units(int count, string state) => new(DateTimeOffset.UnixEpoch, "CDM", DeviceClassId.Cdm, 303, 5, true, 0, null, null,
            "[{\"Number\":4,\"Type\":\"Dispense\",\"Currency\":\"AED\",\"Denomination\":100,\"Count\":" + count + ",\"VendorState\":\"" + state + "\",\"State\":\"" + state + "\"},"
            + "{\"Number\":6,\"Type\":\"Dispense\",\"Currency\":null,\"Denomination\":1000,\"Count\":0,\"VendorState\":\"Missing\",\"State\":\"Missing\"}]",
            new Dictionary<string, string>(), HealthColor.Green);

        var before = StatusChangeDetector.Flatten(Units(20, "Low"));
        var after = StatusChangeDetector.Flatten(Units(0, "Empty"));

        Assert.Contains("Count=20", before["unit4"], StringComparison.Ordinal);
        Assert.Contains("State=Missing", before["unit6"], StringComparison.Ordinal);
        var diff = StatusChangeDetector.Diff(before, after);
        Assert.Single(diff, d => d.StartsWith("unit4:", StringComparison.Ordinal));
        Assert.DoesNotContain(diff, d => d.StartsWith("unit6:", StringComparison.Ordinal));
    }

    [Fact]
    public void StatusChangeDetector_ReportsOnlyRealDifferences_AndIgnoresTimeStamps()
    {
        static StatusCapture Make(string media, string utc) => new(DateTimeOffset.UnixEpoch, "IDC", DeviceClassId.Idc, 201, 5, true, 0, null, null,
            "{\"Media\":\"" + media + "\",\"ObservedUtc\":\"" + utc + "\",\"Nested\":{\"x\":1},\"Sensors\":[{\"Type\":\"Other\",\"State\":\"" + (media == "Present" ? "Clear" : "Active") + "\"}]}",
            new Dictionary<string, string> { ["signals"] = "(none)", ["extra.115000"] = media == "Present" ? "0" : "1" }, HealthColor.Green);

        var a = StatusChangeDetector.Flatten(Make("NotPresent", "2026-12-11T10:00:00Z"));
        var same = StatusChangeDetector.Flatten(Make("NotPresent", "2026-12-11T10:00:05Z"));
        var b = StatusChangeDetector.Flatten(Make("Present", "2026-12-11T10:00:09Z"));

        Assert.Empty(StatusChangeDetector.Diff(a, same));
        var d = StatusChangeDetector.Diff(a, b);
        Assert.Contains("Media: NotPresent → Present", d);
        Assert.Contains("extra.115000: 1 → 0", d);
        Assert.Contains("Sensors[0]: Type=Other, State=Active → Type=Other, State=Clear", d);
        Assert.DoesNotContain(d, x => x.StartsWith("ObservedUtc", StringComparison.Ordinal) || x.StartsWith("Nested", StringComparison.Ordinal));
    }

    [Fact]
    public void ServiceEventNames_CarryTheClassOffset_WithoutGuessingMeaning()
    {
        var e = new XfsServiceEvent { ServiceHandle = 1, ServiceClass = XfsServiceClass.Idc, EventClass = XfsEventClass.Service, EventId = 201, ReceivedUtc = DateTimeOffset.UnixEpoch };
        Assert.Equal("IDC_SERVICE_EVENT_201 (+1)", EventMonitor.ServiceEventName("SERVICE_EVENT", e));
        Assert.Equal("SERVICE_EVENT_55", EventMonitor.ServiceEventName("SERVICE_EVENT", e with { ServiceClass = XfsServiceClass.Unknown, EventId = 55 }));
        Assert.Equal("CDM_USER_EVENT_999", EventMonitor.ServiceEventName("USER_EVENT", e with { ServiceClass = XfsServiceClass.Cdm, EventId = 999 }));
    }

    [Fact]
    public void WindowsPump_HandlesSelfTest_AndDeliversXfsMessages_InBothWindowModes()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the real window and message loop only exist on Windows
        }

        foreach (var messageOnly in new[] { true, false })
        {
            using var pump = new Win32MessagePump(messageOnly);
            var got = new ManualResetEventSlim();
            uint seen = 0;
            pump.Start(m =>
            {
                seen = m.Message;
                got.Set();
            });

            Assert.Equal(messageOnly, pump.IsMessageOnly);
            Assert.NotEqual(0, pump.WindowHandle);
            Assert.True(pump.SelfTest(TimeSpan.FromSeconds(3)), $"self-test failed (messageOnly={messageOnly})");
            Assert.True(PostMessage(pump.WindowHandle, 0x0400 + 9, 0, 0));
            Assert.True(got.Wait(TimeSpan.FromSeconds(3)), $"XFS-range message not delivered (messageOnly={messageOnly})");
            Assert.Equal(0x0400u + 9, seen);
            Assert.Equal(1, pump.MessageCounts[0x0400u + 9]);
            Assert.False(pump.MessageCounts.ContainsKey(Win32MessagePump.SelfTestMessage));
        }
    }

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint hwnd, uint message, nint wParam, nint lParam);
}
