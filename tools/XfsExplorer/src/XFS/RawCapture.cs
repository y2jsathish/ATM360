using System.Runtime.InteropServices;
using Atm360.Xfs;
using Atm360.XfsExplorer.Core;

namespace Atm360.XfsExplorer.XFS;

/// <summary>Builds <see cref="RawXfsResult"/> from a live WFSRESULT. Must be called inside the XFS result decoder (the result is freed afterwards).</summary>
public static class RawCapture
{
    public const int DefaultMaxBytes = 4096;

    public static RawXfsResult Capture(scoped in XfsResultView view, IMemoryProbe probe, int maxBytes = DefaultMaxBytes)
    {
        ArgumentNullException.ThrowIfNull(probe);
        var buffer = view.Buffer;
        var readable = buffer == 0 ? 0 : probe.ReadableBytes(buffer, maxBytes);
        var hex = string.Empty;
        string? note = null;
        if (buffer == 0)
        {
            note = "lpBuffer is null (no payload).";
        }
        else if (readable <= 0)
        {
            note = "Payload not captured: memory could not be verified as readable on this platform.";
        }
        else
        {
            var bytes = new byte[readable];
            Marshal.Copy(buffer, bytes, 0, readable);
            hex = Hex.Format(bytes);
        }

        return new RawXfsResult(view.RequestId, view.ServiceHandle, view.ResultCode, view.CommandOrEventId, view.TimestampLocal,
            unchecked((ulong)buffer), readable, readable >= maxBytes, hex, note);
    }
}

public static class Hex
{
    /// <summary>Classic dump: 16 bytes per line, offset, hex, ASCII.</summary>
    public static string Format(ReadOnlySpan<byte> bytes)
    {
        var sb = new System.Text.StringBuilder();
        for (var offset = 0; offset < bytes.Length; offset += 16)
        {
            var line = bytes.Slice(offset, Math.Min(16, bytes.Length - offset));
            sb.Append(offset.ToString("X4", System.Globalization.CultureInfo.InvariantCulture)).Append("  ");
            for (var i = 0; i < 16; i++)
            {
                sb.Append(i < line.Length ? line[i].ToString("X2", System.Globalization.CultureInfo.InvariantCulture) : "  ").Append(' ');
            }

            sb.Append(' ');
            foreach (var b in line)
            {
                sb.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
            }

            sb.Append('\n');
        }

        return sb.ToString();
    }
}
