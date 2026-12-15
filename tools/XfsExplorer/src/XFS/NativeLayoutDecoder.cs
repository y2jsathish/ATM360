using System.Runtime.InteropServices;
using System.Text;

namespace Atm360.XfsExplorer.XFS;

public sealed record DecodeLimits(int MaxCount = 256, int MaxDepth = 4, int MaxStringBytes = 256, int MaxNodes = 8192);

public sealed record DecodeDiagnostic(string Path, string Severity, string Message);

public sealed record DecodeOutcome(IReadOnlyDictionary<string, object?>? Root, IReadOnlyList<DecodeDiagnostic> Diagnostics)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == "Error");
}

/// <summary>
/// Reads a native structure graph described by a <see cref="LayoutSet"/>. Every read is first checked with the memory probe; a pointer that is not
/// readable, a count above the limit, a string without a terminator within the limit or too many nodes ends that branch with a diagnostic and null,
/// never an exception and never a read outside verified memory. Must be called while the WFSRESULT is still alive (inside the XFS result decoder).
/// </summary>
public sealed class NativeLayoutDecoder(IMemoryProbe probe, DecodeLimits? limits = null)
{
    private readonly DecodeLimits _limits = limits ?? new DecodeLimits();

    public DecodeOutcome Decode(nint address, LayoutSet layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var diagnostics = new List<DecodeDiagnostic>();
        var nodes = 0;
        if (address == 0)
        {
            diagnostics.Add(new DecodeDiagnostic("$", "Error", "The result buffer pointer is null."));
            return new DecodeOutcome(null, diagnostics);
        }

        var root = DecodeStruct(address, layout.Root, layout, "$", 0, diagnostics, ref nodes);
        return new DecodeOutcome(root, diagnostics);
    }

    private Dictionary<string, object?>? DecodeStruct(nint address, string structName, LayoutSet layout, string path, int depth, List<DecodeDiagnostic> d, ref int nodes)
    {
        if (depth > _limits.MaxDepth)
        {
            d.Add(new DecodeDiagnostic(path, "Error", $"Nesting deeper than {_limits.MaxDepth}."));
            return null;
        }

        if (++nodes > _limits.MaxNodes)
        {
            d.Add(new DecodeDiagnostic(path, "Error", $"More than {_limits.MaxNodes} nodes; decoding stopped."));
            return null;
        }

        var fields = layout.Structs[structName];
        var size = fields.Sum(f => SizeOf(f));
        if (probe.ReadableBytes(address, size) < size)
        {
            d.Add(new DecodeDiagnostic(path, "Error", $"{size} bytes at 0x{(ulong)address:X} are not readable; the structure was not read."));
            return null;
        }

        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        var cursor = address;
        foreach (var f in fields)
        {
            var fp = $"{path}.{f.Name}";
            switch (f.Type)
            {
                case "u16":
                    result[f.Name] = (long)(ushort)Marshal.ReadInt16(cursor);
                    break;
                case "u32":
                    result[f.Name] = (long)(uint)Marshal.ReadInt32(cursor);
                    break;
                case "i32":
                    result[f.Name] = (long)Marshal.ReadInt32(cursor);
                    break;
                case "chars":
                    result[f.Name] = ReadChars(cursor, f.Length!.Value);
                    break;
                default:
                    result[f.Name] = null; // pointers are resolved below, once the sibling count fields are known
                    break;
            }

            cursor += SizeOf(f);
        }

        cursor = address;
        foreach (var f in fields)
        {
            var fp = $"{path}.{f.Name}";
            if (f.Type == "ptrOpaque")
            {
                // recorded, never followed: a pointer the lab does not need decoded (kept so the evidence shows whether the provider filled it)
                var raw = Marshal.ReadIntPtr(cursor);
                result[f.Name] = raw == 0 ? null : $"0x{(ulong)raw:X}";
            }
            else if (f.Type is "ptrString" or "ptrMultiString" or "ptrStruct" or "ptrStructPtrArray" or "ptrU16Array" or "ptrU16ZeroTerm")
            {
                var target = Marshal.ReadIntPtr(cursor);
                result[f.Name] = target == 0 ? null : ResolvePointer(f, target, result, layout, fp, depth, d, ref nodes);
                if (target == 0)
                {
                    d.Add(new DecodeDiagnostic(fp, "Info", "Null pointer: the service provider did not report this."));
                }
            }

            cursor += SizeOf(f);
        }

        return result;
    }

    private object? ResolvePointer(FieldDef f, nint target, Dictionary<string, object?> siblings, LayoutSet layout, string path, int depth, List<DecodeDiagnostic> d, ref int nodes)
    {
        switch (f.Type)
        {
            case "ptrString":
                return ReadAsciiz(target, path, d);
            case "ptrMultiString":
                return ReadMulti(target, path, d);
            case "ptrStruct":
                return DecodeStruct(target, f.Struct!, layout, path, depth + 1, d, ref nodes);
            case "ptrU16ZeroTerm":
                return ReadU16ZeroTerminated(target, path, d);
            default:
                break;
        }

        var count = siblings.TryGetValue(f.Count!, out var c) && c is long l ? l : -1;
        if (count < 0 || count > _limits.MaxCount)
        {
            d.Add(new DecodeDiagnostic(path, "Error", $"Count field '{f.Count}' = {count} is outside 0..{_limits.MaxCount}; the array was not read."));
            return null;
        }

        if (f.Type == "ptrU16Array")
        {
            var bytes = (int)count * 2;
            if (probe.ReadableBytes(target, bytes) < bytes)
            {
                d.Add(new DecodeDiagnostic(path, "Error", $"{bytes} bytes at 0x{(ulong)target:X} are not readable."));
                return null;
            }

            var list = new List<object?>();
            for (var i = 0; i < count; i++)
            {
                list.Add((long)(ushort)Marshal.ReadInt16(target + (i * 2)));
            }

            return list;
        }

        var table = (int)count * nint.Size;
        if (probe.ReadableBytes(target, table) < table)
        {
            d.Add(new DecodeDiagnostic(path, "Error", $"The pointer table ({table} bytes at 0x{(ulong)target:X}) is not readable."));
            return null;
        }

        var items = new List<object?>();
        for (var i = 0; i < count; i++)
        {
            var p = Marshal.ReadIntPtr(target + (i * nint.Size));
            if (p == 0)
            {
                d.Add(new DecodeDiagnostic($"{path}[{i}]", "Warning", "Null element pointer."));
                items.Add(null);
                continue;
            }

            items.Add(DecodeStruct(p, f.Struct!, layout, $"{path}[{i}]", depth + 1, d, ref nodes));
        }

        return items;
    }

    private List<object?>? ReadU16ZeroTerminated(nint target, string path, List<DecodeDiagnostic> d)
    {
        var list = new List<object?>();
        for (var i = 0; i < _limits.MaxCount; i++)
        {
            if (probe.ReadableBytes(target + (i * 2), 2) < 2)
            {
                d.Add(new DecodeDiagnostic(path, "Error", $"Element {i} at 0x{(ulong)(target + (i * 2)):X} is not readable before a zero terminator; the list was cut."));
                return list;
            }

            var v = (ushort)Marshal.ReadInt16(target + (i * 2));
            if (v == 0)
            {
                return list;
            }

            list.Add((long)v);
        }

        d.Add(new DecodeDiagnostic(path, "Error", $"No zero terminator within {_limits.MaxCount} entries; the list was cut."));
        return list;
    }

    private static int SizeOf(FieldDef f) => f.Type switch
    {
        "u16" => 2,
        "u32" or "i32" => 4,
        "chars" => f.Length!.Value,
        _ => nint.Size,
    };

    private static string ReadChars(nint address, int length)
    {
        var bytes = new byte[length];
        Marshal.Copy(address, bytes, 0, length);
        var end = Array.IndexOf(bytes, (byte)0);
        return Encoding.ASCII.GetString(bytes, 0, end < 0 ? length : end).Trim();
    }

    private string? ReadAsciiz(nint address, string path, List<DecodeDiagnostic> d)
    {
        var readable = probe.ReadableBytes(address, _limits.MaxStringBytes);
        if (readable <= 0)
        {
            d.Add(new DecodeDiagnostic(path, "Error", $"String pointer 0x{(ulong)address:X} is not readable."));
            return null;
        }

        var bytes = new byte[readable];
        Marshal.Copy(address, bytes, 0, readable);
        var end = Array.IndexOf(bytes, (byte)0);
        if (end < 0)
        {
            d.Add(new DecodeDiagnostic(path, "Error", $"No terminator within {readable} readable bytes; string not read."));
            return null;
        }

        return Encoding.ASCII.GetString(bytes, 0, end);
    }

    private List<string>? ReadMulti(nint address, string path, List<DecodeDiagnostic> d)
    {
        var readable = probe.ReadableBytes(address, _limits.MaxStringBytes * 8);
        if (readable <= 0)
        {
            d.Add(new DecodeDiagnostic(path, "Error", $"List pointer 0x{(ulong)address:X} is not readable."));
            return null;
        }

        var bytes = new byte[readable];
        Marshal.Copy(address, bytes, 0, readable);
        var items = new List<string>();
        var start = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != 0)
            {
                continue;
            }

            if (i == start)
            {
                return items; // empty entry: the double NUL that ends the list
            }

            items.Add(Encoding.ASCII.GetString(bytes, start, i - start));
            start = i + 1;
        }

        d.Add(new DecodeDiagnostic(path, "Error", "The list has no double-NUL terminator within the readable bytes."));
        return null;
    }
}
