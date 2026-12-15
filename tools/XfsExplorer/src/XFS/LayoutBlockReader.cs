using System.Buffers.Binary;
using System.Text;

namespace Atm360.XfsExplorer.XFS;

/// <summary>
/// Reads the scalar fields of ONE captured structure block from bytes (no native memory), using the same pack-1 layout as the live decoder.
/// Pointer fields are returned as their raw address text and are never followed. Used to re-examine exported evidence offline and in regression tests.
/// </summary>
public static class LayoutBlockReader
{
    public static IReadOnlyDictionary<string, object?> ReadScalars(LayoutSet layout, string structName, ReadOnlySpan<byte> block, int pointerSize = 4)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var fields = layout.Structs[structName];
        var size = layout.SizeOf(structName, pointerSize);
        if (block.Length < size)
        {
            throw new ArgumentException($"{structName} needs {size} bytes, got {block.Length}.", nameof(block));
        }

        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        var o = 0;
        foreach (var f in fields)
        {
            switch (f.Type)
            {
                case "u16": result[f.Name] = (long)BinaryPrimitives.ReadUInt16LittleEndian(block[o..]); o += 2; break;
                case "u32": result[f.Name] = (long)BinaryPrimitives.ReadUInt32LittleEndian(block[o..]); o += 4; break;
                case "i32": result[f.Name] = (long)BinaryPrimitives.ReadInt32LittleEndian(block[o..]); o += 4; break;
                case "chars":
                    var raw = block.Slice(o, f.Length!.Value).ToArray();
                    result[f.Name] = Encoding.ASCII.GetString(raw).TrimEnd('\0').Trim();
                    result[f.Name + "#raw"] = raw;
                    o += f.Length.Value;
                    break;
                default:
                    var p = pointerSize == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(block[o..]) : (long)BinaryPrimitives.ReadUInt64LittleEndian(block[o..]);
                    result[f.Name] = p == 0 ? null : $"0x{p:X}";
                    o += pointerSize;
                    break;
            }
        }

        return result;
    }

    /// <summary>Applies the definitions' plausibility rules to one block and returns the failing rule keys (empty = every rule passes).</summary>
    public static IReadOnlyList<string> FailingRules(CimDefinitions defs, string structName, ReadOnlySpan<byte> block)
    {
        var values = ReadScalars(defs.Layout!, structName, block);
        var failing = new List<string>();
        foreach (var r in (defs.Plausibility ?? []).Where(r => r.Struct == structName))
        {
            var ok = values.TryGetValue(r.Field + "#raw", out var raw) ? r.Accepts(null, (byte[]?)raw) : r.Accepts(values[r.Field] as long?, null);
            if (!ok)
            {
                failing.Add($"{r.Struct}.{r.Field}");
            }
        }

        return failing;
    }
}
