using System.Runtime.InteropServices;
using System.Text;

namespace Atm360.Xfs.Native;

/// <summary>SYSTEMTIME as embedded in WFSRESULT. CEN/XFS structures are packed to 1 byte.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WfsSystemTime
{
    public ushort Year;
    public ushort Month;
    public ushort DayOfWeek;
    public ushort Day;
    public ushort Hour;
    public ushort Minute;
    public ushort Second;
    public ushort Milliseconds;
}

/// <summary>WFSVERSION. 2+2+2+257+257 = 520 bytes.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal unsafe struct WfsVersion
{
    public const int DescriptionLength = 257;
    public const int SystemStatusLength = 257;

    public ushort Version;
    public ushort LowVersion;
    public ushort HighVersion;
    public fixed byte Description[DescriptionLength];
    public fixed byte SystemStatus[SystemStatusLength];

    public readonly XfsVersionInfo ToInfo()
    {
        fixed (byte* d = Description)
        fixed (byte* s = SystemStatus)
        {
            return new XfsVersionInfo(
                XfsVersion.FromWord(Version),
                XfsVersion.FromWord(LowVersion),
                XfsVersion.FromWord(HighVersion),
                AnsiToString(d, DescriptionLength),
                AnsiToString(s, SystemStatusLength));
        }
    }

    private static string AnsiToString(byte* p, int max)
    {
        var length = 0;
        while (length < max && p[length] != 0)
        {
            length++;
        }

        return Encoding.Latin1.GetString(p, length);
    }
}

/// <summary>WFSRESULT. Mirrors the layout read by <see cref="XfsResultView"/>.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WfsResult
{
    public uint RequestId;
    public ushort Service;
    public WfsSystemTime Timestamp;
    public int Result;
    public uint CommandOrEventId;
    public nint Buffer;
}
