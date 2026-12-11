using System.Security.Cryptography;
using System.Text;

namespace Atm360.Diagnostics;

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
public enum CustodyEvent
{
    Collected,
    Signed,
    Uploaded,
    Received,
    Verified,
    Accessed,
    Exported,
    Deleted,
}

public sealed record CustodyEntry(int Seq, DateTimeOffset AtUtc, CustodyEvent Event, string Actor, string BundleSha256, string? Detail, string PreviousHash, string Hash);

/// <summary>
/// Chain of custody for one bundle: who touched it, when and what, each entry hashed together with the one before. It travels with the bundle (the agent starts
/// it, the server continues it), so removing or editing an entry shows. The server also writes the same events to the command audit chain.
/// </summary>
public static class CustodyChain
{
    public const string Genesis = "0000000000000000000000000000000000000000000000000000000000000000";

    public static IReadOnlyList<CustodyEntry> Append(IReadOnlyList<CustodyEntry> chain, DateTimeOffset at, CustodyEvent ev, string actor, string bundleSha256, string? detail = null)
    {
        var prev = chain.Count == 0 ? Genesis : chain[^1].Hash;
        var seq = chain.Count + 1;
        var hash = Hash(seq, at, ev, actor, bundleSha256, detail, prev);
        return [.. chain, new CustodyEntry(seq, at, ev, actor, bundleSha256, detail, prev, hash)];
    }

    /// <summary>Returns the sequence number of the first bad entry, or null when intact. Also checks every entry names the same bundle.</summary>
    public static int? FirstBroken(IReadOnlyList<CustodyEntry> chain)
    {
        var prev = Genesis;
        for (var i = 0; i < chain.Count; i++)
        {
            var e = chain[i];
            if (e.Seq != i + 1 || e.PreviousHash != prev || e.Hash != Hash(e.Seq, e.AtUtc, e.Event, e.Actor, e.BundleSha256, e.Detail, e.PreviousHash)
                || !string.Equals(e.BundleSha256, chain[0].BundleSha256, StringComparison.OrdinalIgnoreCase))
            {
                return e.Seq;
            }

            prev = e.Hash;
        }

        return null;
    }

    private static string Hash(int seq, DateTimeOffset at, CustodyEvent ev, string actor, string sha, string? detail, string prev)
    {
        var sb = new StringBuilder();
        void F(string v) => sb.Append(v.Length).Append(':').Append(v).Append('|');
        F(seq.ToString(System.Globalization.CultureInfo.InvariantCulture));
        F(at.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        F(ev.ToString());
        F(actor);
        F(sha);
        F(detail ?? string.Empty);
        F(prev);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }
}

public sealed record StoredBundleInfo(string Id, string TerminalId, DateTimeOffset CreatedUtc, long SizeBytes, bool LegalHold);

/// <summary>Which stored bundles to delete: past the age limit, then oldest first beyond a per-ATM count and a total size. Bundles on legal hold are never selected.</summary>
public sealed record RetentionPolicy(TimeSpan MaxAge, int MaxBundlesPerAtm, long MaxTotalBytes)
{
    public static RetentionPolicy Default { get; } = new(TimeSpan.FromDays(90), 50, 50L * 1024 * 1024 * 1024);

    public IReadOnlyList<StoredBundleInfo> SelectForDeletion(IEnumerable<StoredBundleInfo> all, DateTimeOffset now)
    {
        var list = all.ToList();
        var doomed = new HashSet<string>();
        foreach (var b in list.Where(b => !b.LegalHold && now - b.CreatedUtc > MaxAge))
        {
            doomed.Add(b.Id);
        }

        foreach (var g in list.Where(b => !doomed.Contains(b.Id)).GroupBy(b => b.TerminalId))
        {
            foreach (var b in g.OrderByDescending(b => b.CreatedUtc).Skip(MaxBundlesPerAtm).Where(b => !b.LegalHold))
            {
                doomed.Add(b.Id);
            }
        }

        var total = list.Where(b => !doomed.Contains(b.Id)).Sum(b => b.SizeBytes);
        foreach (var b in list.Where(b => !doomed.Contains(b.Id) && !b.LegalHold).OrderBy(b => b.CreatedUtc))
        {
            if (total <= MaxTotalBytes)
            {
                break;
            }

            doomed.Add(b.Id);
            total -= b.SizeBytes;
        }

        return [.. list.Where(b => doomed.Contains(b.Id))];
    }
}
