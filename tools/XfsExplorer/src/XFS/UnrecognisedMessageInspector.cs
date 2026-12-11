using System.Runtime.InteropServices;
using Atm360.Xfs;
using Atm360.Xfs.Events;
using Atm360.Xfs.Native;

namespace Atm360.XfsExplorer.XFS;

/// <summary>
/// Turns a window message the framework does not know into a diagnostic event that shows what it carried. Memory behind lParam is only
/// read when the probe has confirmed it is readable, because lParam is not guaranteed to be a pointer.
/// </summary>
public static class UnrecognisedMessageInspector
{
    private const int DumpBytes = 96;

    public static XfsDiagnosticEvent Describe(XfsWindowMessage message, IMemoryProbe probe, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(probe);
        var offset = unchecked((long)message.Message - 0x400);
        var detail = $"Unrecognised window message WM_USER+{offset} (0x{message.Message:X}), wParam=0x{message.WParam:X}, lParam=0x{message.LParam:X}.";
        ushort handle = 0;
        var readable = message.LParam == 0 ? 0 : probe.ReadableBytes(message.LParam, DumpBytes);
        if (readable >= XfsResultView.OffsetBuffer + nint.Size)
        {
            var bytes = new byte[readable];
            Marshal.Copy(message.LParam, bytes, 0, readable);
            handle = unchecked((ushort)Marshal.ReadInt16(message.LParam, XfsResultView.OffsetServiceHandle));
            var eventId = unchecked((uint)Marshal.ReadInt32(message.LParam, XfsResultView.OffsetCommandOrEventId));
            var result = Marshal.ReadInt32(message.LParam, XfsResultView.OffsetResultCode);
            var inner = Marshal.ReadIntPtr(message.LParam, XfsResultView.OffsetBuffer);
            detail += $" If it is a WFSRESULT: hService={handle}, result={result}, eventId={eventId}, lpBuffer=0x{inner:X}. First {readable} bytes of lParam: {Convert.ToHexString(bytes)}";
            var innerBytes = inner == 0 ? 0 : probe.ReadableBytes(inner, 128);
            if (innerBytes > 0)
            {
                var payload = new byte[innerBytes];
                Marshal.Copy(inner, payload, 0, innerBytes);
                detail += $" First {innerBytes} bytes of lpBuffer: {Convert.ToHexString(payload)}";
            }
        }
        else
        {
            detail += readable == 0 ? " lParam is null or not readable memory." : $" Only {readable} readable bytes at lParam.";
        }

        return new XfsDiagnosticEvent
        {
            ServiceHandle = handle,
            ServiceClass = XfsServiceClass.Unknown,
            EventClass = XfsEventClass.System,
            EventId = message.Message,
            ReceivedUtc = now,
            Kind = XfsDiagnosticKind.UnrecognisedMessage,
            Detail = detail,
        };
    }
}
