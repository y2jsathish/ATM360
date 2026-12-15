using System.Runtime.InteropServices;
using Atm360.XfsExplorer.Core;

namespace Atm360.XfsExplorer.XFS;

public sealed record DeepCaptureOptions(int MaxRootBytes = 256, int MaxRegionBytes = 256, int MaxRegions = 16, int MaxTotalBytes = 8192, int MaxDepth = 2);

/// <summary>One block of memory reached from the result buffer. <see cref="ReferencedFrom"/> is the address of the pointer word that led here (empty for the root).</summary>
public sealed record RawRegion(ulong Address, string? ReferencedFrom, int Depth, int Bytes, bool Truncated, string Hex);

public sealed record DeepRawCapture(IReadOnlyList<RawRegion> Regions, IReadOnlyList<string> Notes);

/// <summary>
/// FALLBACK evidence capture for a structure whose layout is not known at all (prefer the layout-guided capture, which reads exact structure sizes).
/// The XFS result carries no length, so bytes past the real structure are unrelated heap memory of the process: the defaults are therefore small. It copies the result buffer and, breadth first and within hard budgets, every block
/// that a pointer-sized word in it points to, but only memory the probe confirms readable. A word is a "candidate" pointer: small integers and counts
/// fail the readability check, and an integer that happens to equal a readable address is captured as well, which is harmless (it is only a copy).
/// Nothing is interpreted here. The output is what a header-less layout analysis needs, and it is exported with the addresses.
/// </summary>
public static class DeepRawCaptureEngine
{
    private const long MinPlausibleAddress = 0x10000;

    public static DeepRawCapture Capture(nint buffer, IMemoryProbe probe, DeepCaptureOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(probe);
        var o = options ?? new DeepCaptureOptions();
        var notes = new List<string>();
        var regions = new List<RawRegion>();
        if (buffer == 0)
        {
            notes.Add("lpBuffer is null.");
            return new DeepRawCapture(regions, notes);
        }

        var rootBytes = probe.ReadableBytes(buffer, o.MaxRootBytes);
        if (rootBytes <= 0)
        {
            notes.Add("The result buffer could not be verified as readable; nothing was captured.");
            return new DeepRawCapture(regions, notes);
        }

        var total = 0;
        var seen = new HashSet<ulong>();
        var queue = new Queue<(nint Address, string? From, int Depth, int Max)>();
        queue.Enqueue((buffer, null, 0, o.MaxRootBytes));
        while (queue.Count > 0)
        {
            var (address, from, depth, max) = queue.Dequeue();
            if (!seen.Add(unchecked((ulong)address)))
            {
                continue;
            }

            if (regions.Count >= o.MaxRegions || total >= o.MaxTotalBytes)
            {
                notes.Add($"Budget reached ({regions.Count} regions, {total} bytes); remaining pointers were not followed.");
                break;
            }

            var readable = probe.ReadableBytes(address, Math.Min(max, o.MaxTotalBytes - total));
            if (readable <= 0)
            {
                continue;
            }

            var bytes = new byte[readable];
            Marshal.Copy(address, bytes, 0, readable);
            total += readable;
            regions.Add(new RawRegion(unchecked((ulong)address), from, depth, readable, readable >= max, Hex.Format(bytes)));
            if (depth >= o.MaxDepth)
            {
                continue;
            }

            // pack-1 structures put pointers at ANY byte offset, so every offset is a candidate (readability still decides)
            for (var i = 0; i + nint.Size <= bytes.Length; i++)
            {
                var word = nint.Size == 4 ? (long)BitConverter.ToUInt32(bytes, i) : BitConverter.ToInt64(bytes, i);
                if (word < MinPlausibleAddress || seen.Contains((ulong)word))
                {
                    continue;
                }

                var target = (nint)word;
                if (probe.ReadableBytes(target, 1) > 0)
                {
                    queue.Enqueue((target, $"0x{(ulong)address + (ulong)i:X}", depth + 1, o.MaxRegionBytes));
                }
            }
        }

        notes.Add($"{regions.Count} region(s), {total} byte(s) captured. Pointers are candidates found by readability, not by a layout.");
        return new DeepRawCapture(regions, notes);
    }
}
