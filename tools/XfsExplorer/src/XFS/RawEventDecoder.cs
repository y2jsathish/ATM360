using System.Runtime.InteropServices;
using Atm360.Xfs;

namespace Atm360.XfsExplorer.XFS;

/// <summary>What an event carried, exactly as the service provider wrote it. No interpretation is applied. Bytes is the count captured (limited by the memory probe and <see cref="RawEventDecoder.MaxBytes"/>); Hex is empty and Note says why when nothing was captured.</summary>
public sealed record RawEventPayload(uint EventId, ushort ServiceHandle, int ResultCode, DateTime? DeviceTimestampLocal, int Bytes, bool Truncated, string Hex, string? Note);

/// <summary>
/// Fallback decoder for events nobody has mapped yet: keeps the raw lpBuffer so the engineer sees the evidence even when the event id
/// is unknown. Runs inside the XFS manager's result callback, so it only copies memory the probe has verified.
/// </summary>
public static class RawEventDecoder
{
    public const int MaxBytes = 1024;

    public static object? Decode(scoped in XfsResultView view, IMemoryProbe probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        var buffer = view.Buffer;
        var readable = buffer == 0 ? 0 : probe.ReadableBytes(buffer, MaxBytes);
        var hex = string.Empty;
        string? note = null;
        if (buffer == 0)
        {
            note = "The event has no payload (lpBuffer is null).";
        }
        else if (readable <= 0)
        {
            note = "Payload not captured: memory could not be verified as readable.";
        }
        else
        {
            var bytes = new byte[readable];
            Marshal.Copy(buffer, bytes, 0, readable);
            hex = Convert.ToHexString(bytes, 0, bytes.Length);
            hex = string.Join(' ', Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2)));
        }

        return new RawEventPayload(view.CommandOrEventId, view.ServiceHandle, view.ResultCode, view.TimestampLocal, readable, readable >= MaxBytes, hex, note);
    }
}
