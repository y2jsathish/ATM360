using System.Text;
using System.Text.RegularExpressions;

namespace Atm360.Ej;

public static partial class PanMasker
{
    [GeneratedRegex(@"(?<![\dA-Za-z])(?:\d[ \-]?){12,18}\d(?![\dA-Za-z])", RegexOptions.None, 200)]
    private static partial Regex Candidate();

    /// <summary>
    /// Replaces every digit of a card-number-shaped run (13 to 19 digits that pass the Luhn check) except the last four with '*'. Length and separators are kept,
    /// so the text and its byte offsets stay aligned with the source. Other long numbers are left alone.
    /// </summary>
    public static string Mask(string text, out int masked)
    {
        var n = 0;
        var result = Candidate().Replace(text, m =>
        {
            var digits = m.Value.Count(char.IsDigit);
            if (!Luhn(m.Value))
            {
                return m.Value;
            }

            n++;
            var seen = 0;
            var sb = new StringBuilder(m.Value.Length);
            foreach (var ch in m.Value)
            {
                if (char.IsDigit(ch))
                {
                    seen++;
                    sb.Append(seen > digits - 4 ? ch : '*');
                }
                else
                {
                    sb.Append(ch);
                }
            }

            return sb.ToString();
        });
        masked = n;
        return result;
    }

    internal static bool Luhn(string candidate)
    {
        var d = candidate.Where(char.IsDigit).Select(c => c - '0').ToArray();
        if (d.Length is < 13 or > 19)
        {
            return false;
        }

        var sum = 0;
        var alt = false;
        for (var i = d.Length - 1; i >= 0; i--)
        {
            var v = d[i];
            if (alt)
            {
                v *= 2;
                if (v > 9)
                {
                    v -= 9;
                }
            }

            sum += v;
            alt = !alt;
        }

        return sum % 10 == 0;
    }
}

public sealed record EjRead(EjBatch? Batch, EjCheckpoint Next, bool Rotated);

/// <summary>
/// Reads the next complete records of one EJ file. It opens the file read-only with sharing, so the ATM application keeps writing; it never deletes,
/// renames or changes the source. A record that is still being written is not returned: Line mode stops at the last line terminator, Marker mode at the
/// start of the last, possibly unfinished record. Once the file has been quiet, the unfinished tail is taken too (<c>flushTail</c>).
/// Rotation is detected when the file is shorter than the saved offset or its first bytes no longer match; collection then restarts at offset 0 in a new epoch
/// and the sequence number carries on, so nothing already sent is sent twice and nothing in the new file is skipped.
/// </summary>
public static class EjTailer
{
    private const int PrefixBytes = 256;

    public static EjRead ReadNext(string path, EjProfile profile, EjCheckpoint cp, bool flushTail)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.SequentialScan);
        var len = fs.Length;
        var rotated = false;
        var offset = cp.Offset;
        var epoch = cp.Epoch;
        if (cp.PrefixLength > 0)
        {
            var same = len >= cp.PrefixLength && EjDiscovery.PrefixHash(path, cp.PrefixLength) == cp.PrefixHash;
            if (!same || len < offset)
            {
                rotated = true;
            }
        }
        else if (len < offset)
        {
            rotated = true;
        }

        if (rotated)
        {
            offset = 0;
            epoch++;
        }

        var prefixLen = (int)Math.Min(PrefixBytes, len);
        var prefixHash = prefixLen > 0 ? EjDiscovery.PrefixHash(path, prefixLen) : string.Empty;
        var keepPrefix = cp with { Epoch = epoch, Offset = offset, PrefixLength = rotated || cp.PrefixLength == 0 ? prefixLen : cp.PrefixLength, PrefixHash = rotated || cp.PrefixLength == 0 ? prefixHash : cp.PrefixHash };
        if (len <= offset)
        {
            return new EjRead(null, keepPrefix, rotated);
        }

        var want = (int)Math.Min(profile.MaxBatchBytes, len - offset);
        var buf = new byte[want];
        fs.Position = offset;
        fs.ReadExactly(buf);
        var take = CompleteLength(buf, profile, flushTail && offset + want >= len);
        if (take <= 0)
        {
            return new EjRead(null, keepPrefix, rotated);
        }

        var data = buf.AsSpan(0, take).ToArray();
        var masked = false;
        if (profile.MaskPan)
        {
            var text = Encoding.Latin1.GetString(data);   // one byte per character, so masking keeps every byte position
            var m = PanMasker.Mask(text, out var count);
            if (count > 0)
            {
                data = Encoding.Latin1.GetBytes(m);
                masked = true;
            }
        }

        var seq = cp.Sequence + 1;
        var batch = new EjBatch(cp.Source, epoch, seq, offset, offset + take, data, Hashing.Sha256(data), masked, rotated);
        var next = keepPrefix with { Sequence = seq, Offset = offset + take };
        return new EjRead(batch, next, rotated);
    }

    /// <summary>How many leading bytes of the buffer are whole records.</summary>
    internal static int CompleteLength(byte[] buf, EjProfile profile, bool flushTail)
    {
        var lastNewline = Array.LastIndexOf(buf, (byte)'\n');
        if (profile.Boundary == RecordBoundary.Line)
        {
            return lastNewline >= 0 ? lastNewline + 1 : flushTail ? buf.Length : 0;
        }

        if (flushTail)
        {
            return buf.Length;
        }

        var marker = profile.RecordMarker is { Length: > 0 } m ? Encoding.Latin1.GetBytes(m) : null;
        if (marker is null)
        {
            return lastNewline >= 0 ? lastNewline + 1 : 0;
        }

        // Cut before the start of the last line that begins a record; that record may not be finished.
        var cut = 0;
        var lineStart = 0;
        for (var i = 0; i <= buf.Length; i++)
        {
            if (i == buf.Length || buf[i] == (byte)'\n')
            {
                if (i + 1 <= buf.Length && lineStart > 0 && buf.AsSpan(lineStart).StartsWith(marker))
                {
                    cut = lineStart;
                }

                lineStart = i + 1;
            }
        }

        return cut;
    }
}
