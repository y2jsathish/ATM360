using System.Runtime.InteropServices;
using System.Text;
using Atm360.XfsExplorer.XFS;

namespace Atm360.XfsExplorer.TestSupport;

/// <summary>
/// SYNTHETIC native memory for logic tests: blocks allocated with the real allocator, plus a probe that reports readable bytes only inside those blocks.
/// Nothing here is a CEN/XFS structure; the layouts used with it are invented for the tests and prove decoder logic only.
/// </summary>
public sealed class NativeGraph : IMemoryProbe, IDisposable
{
    private readonly List<(nint Address, int Size)> _blocks = [];
    private readonly int? _firstUnknownLength;
    private bool _adoptedRoot;

    public NativeGraph(int? adoptFirstUnknownAddressWithLength = null) => _firstUnknownLength = adoptFirstUnknownAddressWithLength;

    public nint Alloc(byte[] bytes)
    {
        var p = Marshal.AllocHGlobal(Math.Max(1, bytes.Length));
        Marshal.Copy(bytes, 0, p, bytes.Length);
        _blocks.Add((p, bytes.Length));
        return p;
    }

    public int ReadableBytes(nint address, int max)
    {
        if (address == 0 || max <= 0)
        {
            return 0;
        }

        foreach (var (a, size) in _blocks)
        {
            if (address >= a && address < a + size)
            {
                return (int)Math.Min(max, (a + size) - address);
            }
        }

        if (!_adoptedRoot && _firstUnknownLength is { } len)
        {
            // the first address nobody registered is the result buffer the fake XFS manager allocated; adopt it with the known payload length
            _adoptedRoot = true;
            _blocks.Add((address, len));
            return Math.Min(max, len);
        }

        return 0;
    }

    public void Dispose()
    {
        foreach (var (a, _) in _blocks.Where(b => !(_adoptedRoot && b.Address == _blocks[^1].Address && _firstUnknownLength is not null)))
        {
            Marshal.FreeHGlobal(a);
        }

        _blocks.Clear();
    }
}

/// <summary>Little-endian pack-1 writer.</summary>
public sealed class Packed
{
    private readonly List<byte> _b = [];

    public Packed U16(int v) { _b.AddRange(BitConverter.GetBytes((ushort)v)); return this; }

    public Packed U32(long v) { _b.AddRange(BitConverter.GetBytes((uint)v)); return this; }

    public Packed Chars(string s, int len) { var x = new byte[len]; Encoding.ASCII.GetBytes(s).CopyTo(x, 0); _b.AddRange(x); return this; }

    public Packed Ptr(nint p) { _b.AddRange(nint.Size == 4 ? BitConverter.GetBytes((int)p) : BitConverter.GetBytes((long)p)); return this; }

    public byte[] ToArray() => [.. _b];
}
