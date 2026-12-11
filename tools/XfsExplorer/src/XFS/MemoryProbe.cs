using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Atm360.XfsExplorer.XFS;

/// <summary>
/// Answers "how many bytes starting at this address can be read safely?". A WFSRESULT payload has no length field and a wrong pointer
/// read is an uncatchable access violation, so raw capture is always bounded by this probe.
/// </summary>
public interface IMemoryProbe
{
    /// <summary>Readable bytes from <paramref name="address"/>, at most <paramref name="max"/>. Zero when unreadable or unknown.</summary>
    int ReadableBytes(nint address, int max);
}

/// <summary>A region reported by the operating system: committed and readable, or not.</summary>
public readonly record struct MemoryRegion(nint BaseAddress, long Size, bool Readable);

public interface IRegionQuery
{
    bool TryQuery(nint address, out MemoryRegion region);
}

/// <summary>Walks contiguous readable regions. Pure logic over <see cref="IRegionQuery"/> so it is testable on any OS.</summary>
public sealed class RegionMemoryProbe(IRegionQuery query) : IMemoryProbe
{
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
}

/// <summary>Never reports readable memory. Used where no probe exists (non-Windows): raw capture then records "not captured".</summary>
public sealed class NullMemoryProbe : IMemoryProbe
{
    public int ReadableBytes(nint address, int max) => 0;
}

[SupportedOSPlatform("windows")]
public sealed partial class WindowsRegionQuery : IRegionQuery
{
    private const uint MemCommit = 0x1000;
    private const uint PageNoAccess = 0x01;
    private const uint PageGuard = 0x100;

    public bool TryQuery(nint address, out MemoryRegion region)
    {
        region = default;
        if (VirtualQuery(address, out var info, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0)
        {
            return false;
        }

        var readable = info.State == MemCommit && (info.Protect & (PageNoAccess | PageGuard)) == 0 && info.Protect != 0;
        region = new MemoryRegion(info.BaseAddress, (long)info.RegionSize, readable);
        return true;
    }

    // MEMORY_BASIC_INFORMATION has no PartitionId member on 32-bit Windows (it appears only in the 64-bit layout, where the
    // natural alignment of RegionSize already puts it at the same offset). Declaring it shifted every later field on x86, so the
    // probe saw State/Protect as garbage and refused every address.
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

public static class MemoryProbes
{
    public static IMemoryProbe CreateDefault() =>
        OperatingSystem.IsWindows() ? new RegionMemoryProbe(new WindowsRegionQuery()) : new NullMemoryProbe();
}
