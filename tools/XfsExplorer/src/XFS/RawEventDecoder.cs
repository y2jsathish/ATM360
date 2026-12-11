using System.Runtime.InteropServices;
using Atm360.Xfs;
using Atm360.Xfs.Events;

namespace Atm360.XfsExplorer.XFS;

/// <summary>What an event carried, exactly as the service provider wrote it. No interpretation is applied. Bytes is the count captured (limited by the memory probe and <see cref="RawEventDecoder.MaxBytes"/>); Hex is empty and Note says why when nothing was captured. Interpreted is set only for the generic system event WFS_SYSE_DEVICE_STATUS (id 4), whose WFSDEVSTATUS layout is fixed by the XFS specification.</summary>
public sealed record RawEventPayload(uint EventId, ushort ServiceHandle, int ResultCode, DateTime? DeviceTimestampLocal, int Bytes, bool Truncated, string Hex, string? Note, string? Interpreted = null);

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

        string? interpreted = null;
        if (view.CommandOrEventId == XfsSystemEventIds.DeviceStatus && readable >= 3 * nint.Size)
        {
            // WFSDEVSTATUS { LPSTR lpszPhysicalName; LPSTR lpszWorkstationName; DWORD dwState; }
            var state = Marshal.ReadInt32(buffer, 2 * nint.Size);
            var physical = ReadAnsi(Marshal.ReadIntPtr(buffer, 0), probe);
            var workstation = ReadAnsi(Marshal.ReadIntPtr(buffer, nint.Size), probe);
            interpreted = $"WFS_SYSE_DEVICE_STATUS: state {StateName(state)} ({state}), physical device '{physical}', workstation '{workstation}'";
        }

        return new RawEventPayload(view.CommandOrEventId, view.ServiceHandle, view.ResultCode, view.TimestampLocal, readable, readable >= MaxBytes, hex, note, interpreted);
    }

    /// <summary>WFS_STAT_DEVxxx values of the XFS device state.</summary>
    public static string StateName(int state) => state switch
    {
        0 => "Online",
        1 => "Offline",
        2 => "PowerOff",
        3 => "NoDevice",
        4 => "HardwareError",
        5 => "UserError",
        6 => "Busy",
        7 => "Fraud",
        8 => "PotentialFraud",
        _ => "Unknown",
    };

    private static string ReadAnsi(nint pointer, IMemoryProbe probe)
    {
        const int max = 64;
        var readable = pointer == 0 ? 0 : probe.ReadableBytes(pointer, max);
        if (readable <= 0)
        {
            return "?";
        }

        var bytes = new byte[readable];
        Marshal.Copy(pointer, bytes, 0, readable);
        var end = Array.IndexOf(bytes, (byte)0);
        return System.Text.Encoding.ASCII.GetString(bytes, 0, end < 0 ? readable : end);
    }
}
