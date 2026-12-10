using System.Globalization;
using System.Text;
using Atm360.Xfs;
using Atm360.Xfs.Core;
using Atm360.XfsExplorer.Core;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.Diagnostics.Tools;

/// <summary>Hex viewer support: parse the classic dump the Explorer writes (or a bare hex string) back into bytes.</summary>
public static class HexParser
{
    public static byte[] Parse(string text)
    {
        var bytes = new List<byte>();
        foreach (var rawLine in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length >= 6 && line[4] == ' ' && line[5] == ' ' && IsHex(line[..4]))
            {
                // Dump line: fixed columns, 16 cells of 3 characters starting at column 6. The ASCII column after them is ignored.
                for (var cell = 0; cell < 16; cell++)
                {
                    var start = 6 + (cell * 3);
                    if (start + 2 > line.Length)
                    {
                        break;
                    }

                    var cellText = line.Substring(start, 2);
                    if (IsHex(cellText))
                    {
                        bytes.Add(byte.Parse(cellText, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                    }
                }

                continue;
            }

            var compact = string.Concat(line.Where(c => !char.IsWhiteSpace(c)));
            if (compact.Length > 0 && compact.Length % 2 == 0 && IsHex(compact))
            {
                bytes.AddRange(Convert.FromHexString(compact)); // bare hex, spaced or not
            }
        }

        return [.. bytes];
    }

    private static bool IsHex(string s) => s.All(Uri.IsHexDigit);
}

/// <summary>Buffer viewer: what the bytes at an offset would mean as each primitive type. Interpretation only; nothing is assumed about the structure.</summary>
public sealed record BufferView(int Offset, byte U8, ushort U16, uint U32, int I32, ulong U64, string Ascii, string Utf16, bool PointerSized);

public static class BufferInspector
{
    public static BufferView At(ReadOnlySpan<byte> data, int offset)
    {
        if (offset < 0 || offset >= data.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        var rest = data[offset..];
        var u16 = rest.Length >= 2 ? BitConverter.ToUInt16(rest) : (ushort)0;
        var u32 = rest.Length >= 4 ? BitConverter.ToUInt32(rest) : 0u;
        var u64 = rest.Length >= 8 ? BitConverter.ToUInt64(rest) : 0ul;
        return new BufferView(offset, rest[0], u16, u32, unchecked((int)u32), u64, AsciiAt(rest), Utf16At(rest), rest.Length >= nint.Size);
    }

    public static string AsciiAt(ReadOnlySpan<byte> rest)
    {
        var sb = new StringBuilder();
        foreach (var b in rest[..Math.Min(rest.Length, 256)])
        {
            if (b == 0)
            {
                break;
            }

            _ = sb.Append(b is >= 0x20 and < 0x7F ? (char)b : '.');
        }

        return sb.ToString();
    }

    public static string Utf16At(ReadOnlySpan<byte> rest)
    {
        var sb = new StringBuilder();
        for (var i = 0; i + 1 < Math.Min(rest.Length, 512); i += 2)
        {
            var c = (char)(rest[i] | (rest[i + 1] << 8));
            if (c == 0)
            {
                break;
            }

            _ = sb.Append(char.IsControl(c) ? '.' : c);
        }

        return sb.ToString();
    }
}

public enum FieldType
{
    U8,
    U16,
    U32,
    I32,
    U64,
    Pointer,
    AsciiZ,
}

public sealed record LayoutField(string Name, FieldType Type, int Offset);

public sealed record DecodedField(string Name, string Type, int Offset, string Value, string Hex);

/// <summary>
/// Structure inspector: decodes a buffer against a layout the engineer writes as text, one field per line: <c>name:type@offset</c>
/// (types u8 u16 u32 i32 u64 ptr asciiz). Nothing is dereferenced: pointer fields are shown as values only.
/// </summary>
public static class StructureInspector
{
    public static IReadOnlyList<LayoutField> ParseLayout(string text)
    {
        var fields = new List<LayoutField>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var at = line.IndexOf('@', StringComparison.Ordinal);
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (at < 0 || colon < 0 || colon > at)
            {
                throw new FormatException($"Layout line '{line}' must look like name:type@offset.");
            }

            var type = line[(colon + 1)..at].Trim().ToLowerInvariant() switch
            {
                "u8" => FieldType.U8,
                "u16" => FieldType.U16,
                "u32" => FieldType.U32,
                "i32" => FieldType.I32,
                "u64" => FieldType.U64,
                "ptr" => FieldType.Pointer,
                "asciiz" => FieldType.AsciiZ,
                var t => throw new FormatException($"Unknown field type '{t}'."),
            };
            var offsetText = line[(at + 1)..].Trim();
            var offset = offsetText.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? int.Parse(offsetText[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                : int.Parse(offsetText, CultureInfo.InvariantCulture);
            fields.Add(new LayoutField(line[..colon].Trim(), type, offset));
        }

        return fields;
    }

    public static IReadOnlyList<DecodedField> Decode(ReadOnlySpan<byte> data, IReadOnlyList<LayoutField> layout)
    {
        var result = new List<DecodedField>();
        foreach (var f in layout)
        {
            var size = f.Type switch { FieldType.U8 => 1, FieldType.U16 => 2, FieldType.U32 or FieldType.I32 => 4, FieldType.U64 => 8, FieldType.Pointer => nint.Size, _ => 1 };
            if (f.Offset < 0 || f.Offset + size > data.Length)
            {
                result.Add(new DecodedField(f.Name, f.Type.ToString(), f.Offset, "(outside the buffer)", string.Empty));
                continue;
            }

            var slice = data.Slice(f.Offset, size);
            var value = f.Type switch
            {
                FieldType.U8 => slice[0].ToString(CultureInfo.InvariantCulture),
                FieldType.U16 => BitConverter.ToUInt16(slice).ToString(CultureInfo.InvariantCulture),
                FieldType.U32 => BitConverter.ToUInt32(slice).ToString(CultureInfo.InvariantCulture),
                FieldType.I32 => BitConverter.ToInt32(slice).ToString(CultureInfo.InvariantCulture),
                FieldType.U64 => BitConverter.ToUInt64(slice).ToString(CultureInfo.InvariantCulture),
                FieldType.Pointer => "0x" + (size == 8 ? BitConverter.ToUInt64(slice) : BitConverter.ToUInt32(slice)).ToString("X", CultureInfo.InvariantCulture),
                _ => BufferInspector.AsciiAt(data[f.Offset..]),
            };
            result.Add(new DecodedField(f.Name, f.Type.ToString(), f.Offset, value, Convert.ToHexString(slice)));
        }

        return result;
    }

    /// <summary>The WFSRESULT header as the framework reads it (packed layout; offsets confirmed by the framework's own tests).</summary>
    public const string WfsResultLayout = """
        requestId:u32@0
        hService:u16@4
        timeYear:u16@6
        timeMonth:u16@8
        timeDay:u16@12
        timeHour:u16@14
        timeMinute:u16@16
        timeSecond:u16@18
        hResult:i32@22
        commandOrEventId:u32@26
        lpBuffer:ptr@30
        """;
}

public enum PointerClass
{
    Null,
    ImplausiblySmall,
    Readable,
    Unreadable,
}

public sealed record PointerInfo(ulong Value, PointerClass Class, int ReadableBytes, string Note);

/// <summary>Pointer inspector and raw memory viewer. Every read is bounded by the memory probe first, so a wrong address reports "unreadable" instead of crashing the process.</summary>
public sealed class MemoryInspector(IMemoryProbe probe)
{
    public const int MaxRead = 64 * 1024;

    public PointerInfo Inspect(ulong value)
    {
        if (value == 0)
        {
            return new(value, PointerClass.Null, 0, "Null pointer.");
        }

        if (value < 0x10000)
        {
            return new(value, PointerClass.ImplausiblySmall, 0, "Below 64 KiB: almost certainly a value, not an address. Not read.");
        }

        if (value > (ulong)nint.MaxValue)
        {
            return new(value, PointerClass.Unreadable, 0, "Not representable as an address in this process.");
        }

        var readable = probe.ReadableBytes((nint)value, MaxRead);
        return readable > 0
            ? new(value, PointerClass.Readable, readable, $"{readable} bytes readable from here (capped at {MaxRead}).")
            : new(value, PointerClass.Unreadable, 0, "Not committed readable memory in this process (or no probe on this platform).");
    }

    /// <summary>Reads up to <paramref name="length"/> bytes of this process's memory, or null when the address is not verifiably readable.</summary>
    public byte[]? Read(ulong address, int length)
    {
        var info = Inspect(address);
        if (info.Class != PointerClass.Readable)
        {
            return null;
        }

        var n = Math.Min(Math.Min(length, info.ReadableBytes), MaxRead);
        var bytes = new byte[n];
        System.Runtime.InteropServices.Marshal.Copy((nint)address, bytes, 0, n);
        return bytes;
    }
}

public sealed record ErrorDecoding(int Code, string Name, string Description, string Kind, bool IsSuccess);

public static class XfsErrorDecoder
{
    public static ErrorDecoding Decode(int code)
    {
        if (XfsResultCodes.IsSuccess(code))
        {
            return new(code, "WFS_SUCCESS", "The call succeeded.", "Success", true);
        }

        var kind = XfsErrorTranslator.Classify(code);
        var known = Enum.IsDefined(typeof(XfsResultCode), code);
        var name = known ? ((XfsResultCode)code).ToString() : XfsResultCodes.TryGetClassError(code, out _, out _) ? "Service-class error" : "Unknown";
        return new(code, name, XfsResultCodes.Describe(code), kind.ToString(), false);
    }
}

/// <summary>Event replay viewer: steps through a recorded event list, rebuilding what had been seen at any point.</summary>
public sealed class EventReplay(IReadOnlyList<ExplorerEvent> events)
{
    private readonly IReadOnlyList<ExplorerEvent> _events = [.. events.OrderBy(e => e.Timestamp).ThenBy(e => e.Sequence)];

    /// <summary>Number of events already "seen" (0 = before the first).</summary>
    public int Position { get; private set; }

    public int Count => _events.Count;

    public ExplorerEvent? Current => Position == 0 ? null : _events[Position - 1];

    public IReadOnlyList<ExplorerEvent> Seen => [.. _events.Take(Position)];

    public ExplorerEvent? StepForward() => Position < _events.Count ? _events[Position++] : null;

    public void StepBack() => Position = Math.Max(0, Position - 1);

    public void Reset() => Position = 0;

    public void SeekTo(DateTimeOffset time) => Position = _events.Count(e => e.Timestamp <= time);

    /// <summary>Time to wait before showing the next event when replaying at <paramref name="speed"/> times real time.</summary>
    public TimeSpan DelayToNext(double speed)
    {
        if (Position == 0 || Position >= _events.Count || speed <= 0)
        {
            return TimeSpan.Zero;
        }

        return (_events[Position].Timestamp - _events[Position - 1].Timestamp) / speed;
    }
}
