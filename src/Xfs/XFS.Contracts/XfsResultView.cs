using System.Runtime.InteropServices;

namespace Atm360.Xfs;

/// <summary>
/// Read-only view over a native WFSRESULT. It is a <c>ref struct</c> on purpose: the memory belongs to the
/// XFS manager and is freed (WFSFreeResult) as soon as the decoder callback returns, so a view must never be
/// stored, captured or returned. Decoders copy everything they need into managed objects.
/// Layout (packed to 1 byte): RequestID u32 @0, hService u16 @4, SYSTEMTIME @6 (16 bytes), hResult i32 @22,
/// command code / event id u32 @26, lpBuffer pointer @30.
/// </summary>
public readonly ref struct XfsResultView
{
    public const int OffsetRequestId = 0;
    public const int OffsetServiceHandle = 4;
    public const int OffsetTimestamp = 6;
    public const int OffsetResultCode = 22;
    public const int OffsetCommandOrEventId = 26;
    public const int OffsetBuffer = 30;

    private const int MaxPointerArrayLength = 4096;
    private const int MaxStringLength = 65536;

    private readonly nint _result;

    public XfsResultView(nint resultPointer)
    {
        if (resultPointer == 0)
        {
            throw new ArgumentException("WFSRESULT pointer must not be null.", nameof(resultPointer));
        }

        _result = resultPointer;
    }

    public nint Pointer => _result;

    public uint RequestId => unchecked((uint)Marshal.ReadInt32(_result, OffsetRequestId));

    public ushort ServiceHandle => unchecked((ushort)Marshal.ReadInt16(_result, OffsetServiceHandle));

    public int ResultCode => Marshal.ReadInt32(_result, OffsetResultCode);

    /// <summary>Command code for completions of execute requests, event id for events.</summary>
    public uint CommandOrEventId => unchecked((uint)Marshal.ReadInt32(_result, OffsetCommandOrEventId));

    /// <summary>Address of the class-specific payload (lpBuffer). Zero when the result carries no data.</summary>
    public nint Buffer => Marshal.ReadIntPtr(_result, OffsetBuffer);

    /// <summary>SYSTEMTIME of the result as written by the service provider (local time of the ATM). Null if unset or invalid.</summary>
    public DateTime? TimestampLocal
    {
        get
        {
            int year = (ushort)Marshal.ReadInt16(_result, OffsetTimestamp);
            int month = (ushort)Marshal.ReadInt16(_result, OffsetTimestamp + 2);
            int day = (ushort)Marshal.ReadInt16(_result, OffsetTimestamp + 6);
            int hour = (ushort)Marshal.ReadInt16(_result, OffsetTimestamp + 8);
            int minute = (ushort)Marshal.ReadInt16(_result, OffsetTimestamp + 10);
            int second = (ushort)Marshal.ReadInt16(_result, OffsetTimestamp + 12);
            int millisecond = (ushort)Marshal.ReadInt16(_result, OffsetTimestamp + 14);
            try
            {
                return new DateTime(year, month, day, hour, minute, second, millisecond, DateTimeKind.Unspecified);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }
    }

    // ---- helpers for class-specific payload decoding (used by the Phase 5 mappers) ----

    public static int ReadInt32(nint address) => Marshal.ReadInt32(address);

    public static uint ReadUInt32(nint address) => unchecked((uint)Marshal.ReadInt32(address));

    public static ushort ReadUInt16(nint address) => unchecked((ushort)Marshal.ReadInt16(address));

    public static nint ReadPointer(nint address) => Marshal.ReadIntPtr(address);

    public static T ReadStruct<T>(nint address)
        where T : unmanaged
    {
        if (address == 0)
        {
            throw new ArgumentException("Cannot read a structure from a null pointer.", nameof(address));
        }

        return Marshal.PtrToStructure<T>(address);
    }

    /// <summary>Reads a NUL-terminated ANSI string. Returns null for a null pointer.</summary>
    public static string? ReadAnsiString(nint address)
    {
        if (address == 0)
        {
            return null;
        }

        var length = 0;
        while (length < MaxStringLength && Marshal.ReadByte(address, length) != 0)
        {
            length++;
        }

        return length == 0 ? string.Empty : Marshal.PtrToStringAnsi(address, length);
    }

    /// <summary>Reads a NULL-terminated array of pointers (the usual XFS list form, e.g. LPWFSCDMCUNIT*).</summary>
    public static nint[] ReadPointerArray(nint arrayAddress)
    {
        if (arrayAddress == 0)
        {
            return [];
        }

        var items = new List<nint>();
        for (var i = 0; i < MaxPointerArrayLength; i++)
        {
            var p = Marshal.ReadIntPtr(arrayAddress, i * nint.Size);
            if (p == 0)
            {
                return [.. items];
            }

            items.Add(p);
        }

        throw new InvalidDataException($"XFS pointer array exceeded {MaxPointerArrayLength} entries without a terminator.");
    }

    /// <summary>Reads a list of strings terminated by an empty string (double NUL), the XFS "lpszExtra" form.</summary>
    public static string[] ReadMultiString(nint address)
    {
        if (address == 0)
        {
            return [];
        }

        var items = new List<string>();
        var offset = 0;
        while (offset < MaxStringLength)
        {
            var s = ReadAnsiString(address + offset);
            if (string.IsNullOrEmpty(s))
            {
                break;
            }

            items.Add(s);
            offset += s.Length + 1;
        }

        return [.. items];
    }

    public static byte[] ReadBytes(nint address, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        var bytes = new byte[length];
        if (length > 0)
        {
            Marshal.Copy(address, bytes, 0, length);
        }

        return bytes;
    }
}

/// <summary>Turns a native result into a managed object. Runs while the native memory is alive; must be fast and must not block.</summary>
public delegate T XfsResultDecoder<out T>(scoped in XfsResultView result);
