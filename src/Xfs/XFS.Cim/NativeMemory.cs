using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Atm360.Xfs.Cim;

/// <summary>
/// Read access to native memory that never trusts a pointer. A WFSRESULT payload carries no length and a wrong read is an uncatchable access violation,
/// so every CIM decode asks first how many bytes from an address are readable and reads no more than that.
/// </summary>
public interface INativeMemory
{
    /// <summary>Size of a pointer in the structures being read (4 for the 32-bit XFS stack, 8 in a 64-bit process).</summary>
    int PointerSize { get; }

    /// <summary>Readable bytes from <paramref name="address"/>, at most <paramref name="max"/>. Zero when unreadable or unknown.</summary>
    int ReadableBytes(nint address, int max);

    /// <summary>Copies <paramref name="count"/> bytes. Callers must have confirmed the range with <see cref="ReadableBytes"/>.</summary>
    void Copy(nint address, byte[] destination, int count);
}

public readonly record struct NativeRegion(nint BaseAddress, long Size, bool Readable);

public interface IRegionQuery
{
    bool TryQuery(nint address, out NativeRegion region);
}

/// <summary>Walks contiguous readable regions reported by an <see cref="IRegionQuery"/>. Pure logic, testable on any OS.</summary>
public sealed class RegionNativeMemory(IRegionQuery query) : INativeMemory
{
    public int PointerSize => nint.Size;

    public int ReadableBytes(nint address, int max)
    {
        if (address == 0 || max <= 0)
        {
            return 0;
        }

        long total = 0;
        var cursor = address;
        while (total < max)
        {
            if (!query.TryQuery(cursor, out var region) || !region.Readable)
            {
                break;
            }

            var end = (long)region.BaseAddress + region.Size;
            var available = end - (long)cursor;
            if (available <= 0)
            {
                break;
            }

            total += available;
            cursor = (nint)end;
        }

        return (int)Math.Min(total, max);
    }

    public void Copy(nint address, byte[] destination, int count) => Marshal.Copy(address, destination, 0, count);
}

/// <summary>Reports nothing as readable. Used where no probe exists (non-Windows): a CIM decode then ends with "not readable", never with a guess.</summary>
public sealed class NullNativeMemory : INativeMemory
{
    public int PointerSize => nint.Size;

    public int ReadableBytes(nint address, int max) => 0;

    public void Copy(nint address, byte[] destination, int count) => throw new InvalidOperationException("No readable native memory.");
}

[SupportedOSPlatform("windows")]
public sealed partial class WindowsRegionQuery : IRegionQuery
{
    private const uint MemCommit = 0x1000;
    private const uint PageNoAccess = 0x01;
    private const uint PageGuard = 0x100;

    public bool TryQuery(nint address, out NativeRegion region)
    {
        region = default;
        if (VirtualQuery(address, out var info, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0)
        {
            return false;
        }

        var readable = info.State == MemCommit && (info.Protect & (PageNoAccess | PageGuard)) == 0 && info.Protect != 0;
        region = new NativeRegion(info.BaseAddress, (long)info.RegionSize, readable);
        return true;
    }

    // MEMORY_BASIC_INFORMATION has no PartitionId member on 32-bit Windows; declaring it shifts every later field on x86 (found with the Explorer on the DN200V).
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nuint VirtualQuery(nint address, out MemoryBasicInformation buffer, nuint length);
}

public static class NativeMemories
{
    public static INativeMemory CreateDefault() =>
        OperatingSystem.IsWindows() ? new RegionNativeMemory(new WindowsRegionQuery()) : new NullNativeMemory();
}
