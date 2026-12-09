using System.Runtime.InteropServices;
using Atm360.Xfs;

namespace Atm360.Devices.Xfs;

/// <summary>
/// Reads a packed XFS structure field by field in declaration order. Making the layout a sequence of reads (instead of
/// scattered magic offsets) keeps each translator readable next to the structure definition in the specification.
/// </summary>
internal ref struct PayloadReader
{
    private readonly nint _base;
    private int _offset;

    public PayloadReader(nint baseAddress)
    {
        if (baseAddress == 0)
        {
            throw new ArgumentException("Payload pointer must not be null.", nameof(baseAddress));
        }

        _base = baseAddress;
        _offset = 0;
    }

    public readonly int Offset => _offset;

    public ushort U16()
    {
        var v = XfsResultView.ReadUInt16(_base + _offset);
        _offset += 2;
        return v;
    }

    public uint U32()
    {
        var v = XfsResultView.ReadUInt32(_base + _offset);
        _offset += 4;
        return v;
    }

    public nint Ptr()
    {
        var v = XfsResultView.ReadPointer(_base + _offset);
        _offset += nint.Size;
        return v;
    }

    public void Skip(int bytes) => _offset += bytes;

    public ushort[] U16Array(int count)
    {
        var values = new ushort[count];
        for (var i = 0; i < count; i++)
        {
            values[i] = U16();
        }

        return values;
    }

    /// <summary>Fixed-size, NUL-padded ASCII field (for example cUnitID[5], cCurrencyID[3]).</summary>
    public string FixedAscii(int length)
    {
        var bytes = XfsResultView.ReadBytes(_base + _offset, length);
        _offset += length;
        var end = Array.IndexOf(bytes, (byte)0);
        return System.Text.Encoding.ASCII.GetString(bytes, 0, end < 0 ? length : end).Trim();
    }

    public static string? ReadString(nint pointer) => pointer == 0 ? null : Marshal.PtrToStringAnsi(pointer);
}
