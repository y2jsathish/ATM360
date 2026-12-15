using System.Runtime.InteropServices;
using System.Text;
using Atm360.Xfs;

namespace DeviceTests;

/// <summary>Builds unmanaged XFS payloads and WFSRESULT headers. Frees everything on dispose.</summary>
internal sealed class Wire : IDisposable
{
    private readonly List<nint> _allocations = [];

    public nint Alloc(byte[] bytes)
    {
        var p = Marshal.AllocHGlobal(Math.Max(bytes.Length, 1));
        Marshal.Copy(bytes, 0, p, bytes.Length);
        _allocations.Add(p);
        return p;
    }

    /// <summary>NUL-separated, double-NUL-terminated list (lpszExtra form).</summary>
    public nint MultiString(params string[] entries)
    {
        var sb = new StringBuilder();
        foreach (var e in entries)
        {
            sb.Append(e).Append('\0');
        }

        sb.Append('\0');
        return Alloc(Encoding.ASCII.GetBytes(sb.ToString()));
    }

    public nint AnsiString(string value) => Alloc(Encoding.ASCII.GetBytes(value + "\0"));

    public nint PointerArray(params nint[] pointers)
    {
        var w = new PayloadWriter();
        foreach (var p in pointers)
        {
            w.Ptr(p);
        }

        return Alloc(w.ToArray());
    }

    /// <summary>Allocates a WFSRESULT whose lpBuffer points at <paramref name="payload"/>.</summary>
    public nint Result(nint payload, int resultCode = 0, ushort service = 1, uint commandOrEventId = 0)
    {
        var size = XfsResultView.OffsetBuffer + nint.Size;
        var p = Marshal.AllocHGlobal(size);
        _allocations.Add(p);
        for (var i = 0; i < size; i++)
        {
            Marshal.WriteByte(p, i, 0);
        }

        Marshal.WriteInt16(p, XfsResultView.OffsetServiceHandle, (short)service);
        Marshal.WriteInt16(p, XfsResultView.OffsetTimestamp, 2026);
        Marshal.WriteInt16(p, XfsResultView.OffsetTimestamp + 2, 12);
        Marshal.WriteInt16(p, XfsResultView.OffsetTimestamp + 6, 9);
        Marshal.WriteInt32(p, XfsResultView.OffsetResultCode, resultCode);
        Marshal.WriteInt32(p, XfsResultView.OffsetCommandOrEventId, unchecked((int)commandOrEventId));
        Marshal.WriteIntPtr(p, XfsResultView.OffsetBuffer, payload);
        return p;
    }

    public nint Result(PayloadWriter payload, int resultCode = 0) => Result(Alloc(payload.ToArray()), resultCode);

    public void Dispose()
    {
        foreach (var p in _allocations)
        {
            Marshal.FreeHGlobal(p);
        }

        _allocations.Clear();
    }
}

internal sealed class PayloadWriter
{
    private readonly MemoryStream _ms = new();

    public PayloadWriter U16(int v)
    {
        _ms.Write(BitConverter.GetBytes((ushort)v));
        return this;
    }

    public PayloadWriter U32(uint v)
    {
        _ms.Write(BitConverter.GetBytes(v));
        return this;
    }

    public PayloadWriter Ptr(nint v)
    {
        _ms.Write(nint.Size == 8 ? BitConverter.GetBytes((long)v) : BitConverter.GetBytes((int)v));
        return this;
    }

    public PayloadWriter Ascii(string value, int length)
    {
        var bytes = new byte[length];
        Encoding.ASCII.GetBytes(value, 0, Math.Min(value.Length, length), bytes, 0);
        _ms.Write(bytes);
        return this;
    }

    public PayloadWriter U16s(int count, params int[] valuesFromStart)
    {
        for (var i = 0; i < count; i++)
        {
            U16(i < valuesFromStart.Length ? valuesFromStart[i] : 0);
        }

        return this;
    }

    public byte[] ToArray() => _ms.ToArray();
}

/// <summary>Builders that mirror the structure definitions, written independently of the production readers.</summary>
internal static class Payloads
{
    public static PayloadWriter Idc(int device, int media = 0, int retain = 0, int security = 0, int cards = 0, nint extra = 0) =>
        new PayloadWriter().U16(device).U16(media).U16(retain).U16(security).U16(cards).U16(0).Ptr(extra);

    public static PayloadWriter Cdm(int device, int safeDoor = 3, int dispenser = 0, nint extra = 0) =>
        new PayloadWriter().U16(device).U16(safeDoor).U16(dispenser).U16(0).Ptr(0).Ptr(extra);

    public static PayloadWriter Cim(int device, int door = 3, int acceptor = 0, nint extra = 0) =>
        new PayloadWriter().U16(device).U16(door).U16(acceptor).U16(0).U16(0).U16(0).U32(0).Ptr(0).Ptr(extra);

    public static PayloadWriter Ptr(int device, int media = 0, int[]? supplies = null, int toner = 0) =>
        new PayloadWriter().U16(device).U16(media).U16s(16, supplies ?? [0]).U16(toner).U16(0).U16(0);

    public static PayloadWriter Pin(int device, int enc = 0) => new PayloadWriter().U16(device).U16(enc);

    public static PayloadWriter Siu(int device, int[]? doors = null, int[]? aux = null) =>
        new PayloadWriter().U16(device).U16s(16, doors ?? []).U16s(16).U16s(16, aux ?? []);

    public static byte[] CashUnit(Wire wire, int number, int type, string name, string unitId, string currency, uint value, uint initial, uint count, uint rejects, uint min, uint max, int status) =>
        new PayloadWriter().U16(number).U16(type).Ptr(wire.AnsiString(name)).Ascii(unitId, 5).Ascii(currency, 3)
            .U32(value).U32(initial).U32(count).U32(rejects).U32(min).U32(max).U32(0).U16(status).U16(0).Ptr(0).ToArray();

    public static PayloadWriter CashUnitInfo(Wire wire, params byte[][] units)
    {
        var pointers = units.Select(u => wire.Alloc(u)).ToArray();
        return new PayloadWriter().U16(0).U16(units.Length).Ptr(pointers.Length == 0 ? 0 : wire.PointerArray(pointers));
    }
}
