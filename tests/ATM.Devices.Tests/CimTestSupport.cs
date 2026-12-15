using System.Text.Json;
using Atm360.Xfs.Cim;

namespace DeviceTests;

/// <summary>
/// Native memory made of explicit blocks at explicit addresses. A read is "readable" only inside one block, which is the conservative reading of a probe:
/// the decoder must never need a byte that no block holds. 32-bit pointers, as on the DN200V XFS stack.
/// </summary>
internal sealed class FakeNativeMemory(int pointerSize = 4) : INativeMemory
{
    private readonly SortedDictionary<long, byte[]> _blocks = [];

    public int PointerSize => pointerSize;

    public int Reads { get; private set; }

    public void Add(long address, byte[] bytes) => _blocks[address] = bytes;

    public byte[] Get(long address) => _blocks[address];

    public void Patch(long address, int offset, byte[] bytes) => Array.Copy(bytes, 0, _blocks[address], offset, bytes.Length);

    public void Remove(long address) => _blocks.Remove(address);

    public FakeNativeMemory Clone()
    {
        var copy = new FakeNativeMemory(pointerSize);
        foreach (var (a, b) in _blocks)
        {
            copy.Add(a, (byte[])b.Clone());
        }

        return copy;
    }

    public int ReadableBytes(nint address, int max)
    {
        var a = (long)address;
        foreach (var (start, bytes) in _blocks)
        {
            if (a >= start && a < start + bytes.Length)
            {
                return (int)Math.Min(max, start + bytes.Length - a);
            }
        }

        return 0;
    }

    public void Copy(nint address, byte[] destination, int count)
    {
        Reads++;
        var a = (long)address;
        foreach (var (start, bytes) in _blocks)
        {
            if (a >= start && a + count <= start + bytes.Length)
            {
                Array.Copy(bytes, a - start, destination, 0, count);
                return;
            }
        }

        throw new InvalidOperationException($"Copy of {count} bytes at {a:X} was not confirmed readable.");
    }
}

internal static class DnFixtures
{
    public const long RootAddress = 171215968;

    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    /// <summary>The real DN200V Stage A 1.2.1 graph (exact-size blocks at their 32-bit addresses).</summary>
    public static FakeNativeMemory StageAGraph()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(FixturePath("dn200v-stagea-1.2.1-native-graph.json")));
        var memory = new FakeNativeMemory(4);
        foreach (var r in doc.RootElement.GetProperty("regions").EnumerateArray())
        {
            memory.Add(r.GetProperty("address").GetInt64(), Convert.FromHexString(r.GetProperty("hex").GetString()!));
        }

        return memory;
    }

    public sealed record Confirmed(int LogicalId, string PhysicalId, string? Currency, long? Denomination, int NoteCount, string Status);

    public static IReadOnlyList<Confirmed> ConfirmedUnits()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(FixturePath("dn200v-stageb-confirmed-units.json")));
        return [.. doc.RootElement.EnumerateArray().Select(e => new Confirmed(
            e.GetProperty("logicalId").GetInt32(),
            e.GetProperty("physicalId").GetString()!,
            e.GetProperty("currency").ValueKind == JsonValueKind.Null ? null : e.GetProperty("currency").GetString(),
            e.GetProperty("denomination").ValueKind == JsonValueKind.Null ? null : e.GetProperty("denomination").GetInt64(),
            e.GetProperty("noteCount").GetInt32(),
            e.GetProperty("status").GetString()!))];
    }

    /// <summary>The address of WFSCIMCASHIN number <paramref name="index"/> (0-based) in the Stage A graph, read through the real pointer table.</summary>
    public static long UnitAddress(FakeNativeMemory memory, int index)
    {
        var root = memory.Get(RootAddress);
        var table = BitConverter.ToUInt32(root, 2);
        return BitConverter.ToUInt32(memory.Get(table), index * 4);
    }
}
