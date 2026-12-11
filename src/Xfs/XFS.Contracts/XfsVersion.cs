namespace Atm360.Xfs;

/// <summary>
/// A CEN/XFS version such as 3.30. On the wire a version is one 16-bit word:
/// low byte = major, high byte = minor (so 3.10 is 0x0A03).
/// </summary>
public readonly record struct XfsVersion(byte Major, byte Minor) : IComparable<XfsVersion>
{
    public static XfsVersion FromWord(ushort word) => new((byte)(word & 0xFF), (byte)(word >> 8));

    public ushort ToWord() => (ushort)(Major | (Minor << 8));

    public int CompareTo(XfsVersion other) => ToWord() == other.ToWord() ? 0
        : Major != other.Major ? Major.CompareTo(other.Major) : Minor.CompareTo(other.Minor);

    public static bool operator <(XfsVersion left, XfsVersion right) => left.CompareTo(right) < 0;
    public static bool operator >(XfsVersion left, XfsVersion right) => left.CompareTo(right) > 0;
    public static bool operator <=(XfsVersion left, XfsVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >=(XfsVersion left, XfsVersion right) => left.CompareTo(right) >= 0;

    public override string ToString() => $"{Major}.{Minor:00}";
}

/// <summary>
/// A range of acceptable versions, passed to WFSStartUp and WFSOpen.
/// Encoded as one DWORD: low word = lowest acceptable version, high word = highest.
/// The encoding lives in <see cref="ToDword"/> only, so it can be corrected in one place
/// if a vendor's XFS manager deviates from the specification.
/// </summary>
public readonly record struct XfsVersionRange
{
    public XfsVersionRange(XfsVersion low, XfsVersion high)
    {
        if (high < low)
        {
            throw new ArgumentException("High version must not be lower than low version.", nameof(high));
        }

        Low = low;
        High = high;
    }

    public XfsVersion Low { get; }

    public XfsVersion High { get; }

    /// <summary>
    /// Default encoding: high word = highest, low word = lowest. When true the words are exchanged (high word = lowest). Some XFS
    /// managers read the range the other way round; the Explorer tries both on a version error and reports which one worked.
    /// </summary>
    public bool WordsSwapped { get; init; }

    public uint ToDword() => WordsSwapped
        ? ((uint)Low.ToWord() << 16) | High.ToWord()
        : ((uint)High.ToWord() << 16) | Low.ToWord();

    public bool Contains(XfsVersion version) => version >= Low && version <= High;

    public override string ToString() => WordsSwapped ? $"{Low}-{High} (words swapped)" : $"{Low}-{High}";
}

/// <summary>Version information returned by WFSStartUp and WFSOpen (WFSVERSION).</summary>
public sealed record XfsVersionInfo(
    XfsVersion Version,
    XfsVersion Lowest,
    XfsVersion Highest,
    string Description,
    string SystemStatus);
