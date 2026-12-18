using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Atm360.Ej;

/// <summary>One use of journal content or metadata. The reason is mandatory for a download. No journal text is ever put in an entry.</summary>
public sealed record EjAccessEntry(string Actor, string Action, int? AtmId, string? Reason, string? SourceIp);

public sealed record EjAccessRow(long Seq, DateTimeOffset AtUtc, EjAccessEntry Entry, string PreviousHash, string RowHash);

public sealed record EjChainCheck(bool Ok, long? BadSeq, string? Problem);

public interface IEjAccessAudit
{
    /// <summary>Appends one row. Throws when the row cannot be recorded, so the caller refuses the access instead of leaving it unaudited.</summary>
    Task AppendAsync(EjAccessEntry entry, CancellationToken ct);
}

/// <summary>Storage for the EJ access chain (ej.AccessAudit). <see cref="TryAppendAsync"/> is false when another writer took that sequence first.</summary>
public interface IEjAccessSink
{
    Task<(long Seq, string RowHash)?> HeadAsync(CancellationToken ct);

    Task<bool> TryAppendAsync(EjAccessRow row, CancellationToken ct);

    Task<IReadOnlyList<EjAccessRow>> ReadAllAsync(CancellationToken ct);
}

public sealed class InMemoryEjAccessSink : IEjAccessSink
{
    private readonly List<EjAccessRow> _rows = [];
    private readonly Lock _gate = new();

    public IReadOnlyList<EjAccessRow> Rows { get { lock (_gate) { return [.. _rows]; } } }

    public Task<(long Seq, string RowHash)?> HeadAsync(CancellationToken ct)
    {
        lock (_gate) { return Task.FromResult<(long, string)?>(_rows.Count == 0 ? null : (_rows[^1].Seq, _rows[^1].RowHash)); }
    }

    public Task<IReadOnlyList<EjAccessRow>> ReadAllAsync(CancellationToken ct) => Task.FromResult(Rows);

    public Task<bool> TryAppendAsync(EjAccessRow row, CancellationToken ct)
    {
        lock (_gate)
        {
            var head = _rows.Count == 0 ? null : _rows[^1];
            if (row.Seq != (head?.Seq ?? 0) + 1 || row.PreviousHash != (head?.RowHash ?? EjAccessChain.Genesis)) { return Task.FromResult(false); }
            _rows.Add(row);
            return Task.FromResult(true);
        }
    }
}

/// <summary>
/// Hash chain over EJ access, the same idea as the command audit: each row's HMAC covers its fields and the previous row's hash, so an edit or a removed row shows up.
/// Matches ej.AccessAudit (db/32_RemoteOps_EJ.sql): Download needs a reason of at least 5 characters, and a reason is at most 300.
/// </summary>
public sealed class EjAccessChain(IEjAccessSink sink, byte[] hmacKey, TimeProvider time) : IEjAccessAudit
{
    public const string Genesis = "0000000000000000000000000000000000000000000000000000000000000000";
    public const int MaxReasonLength = 300;
    public const int MinDownloadReasonLength = 5;

    private static readonly HashSet<string> Actions = new(StringComparer.Ordinal) { "List", "Search", "Download", "Verify", "PolicyChange" };

    public async Task AppendAsync(EjAccessEntry entry, CancellationToken ct)
    {
        if (!Actions.Contains(entry.Action)) { throw new ArgumentException("Unknown EJ access action.", nameof(entry)); }
        if (entry.Actor.Length is 0 or > 128) { throw new ArgumentException("The actor is required.", nameof(entry)); }
        if (entry.Reason is { Length: > MaxReasonLength }) { throw new ArgumentException("The reason is too long.", nameof(entry)); }
        if (entry.Action == "Download" && (entry.Reason is null || entry.Reason.Trim().Length < MinDownloadReasonLength)) { throw new ArgumentException("A download needs a reason.", nameof(entry)); }
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var head = await sink.HeadAsync(ct);
            var row = Seal((head?.Seq ?? 0) + 1, time.GetUtcNow(), entry, head?.RowHash ?? Genesis, hmacKey);
            if (await sink.TryAppendAsync(row, ct)) { return; }
        }

        throw new InvalidOperationException("The EJ access trail is too contended to append to; the access is refused rather than left unaudited.");
    }

    public async Task<EjChainCheck> VerifyAsync(CancellationToken ct) => Verify(await sink.ReadAllAsync(ct), hmacKey);

    public static EjAccessRow Seal(long seq, DateTimeOffset at, EjAccessEntry e, string previousHash, byte[] key)
    {
        // ej.AccessAudit.AtUtc is DATETIME2(3): hash whole milliseconds so a row still verifies after a round trip through SQL Server.
        at = new DateTimeOffset(at.UtcDateTime.Ticks - (at.UtcDateTime.Ticks % TimeSpan.TicksPerMillisecond), TimeSpan.Zero);
        return new EjAccessRow(seq, at, e, previousHash, Hash(seq, at, e, previousHash, key));
    }

    public static string Hash(long seq, DateTimeOffset at, EjAccessEntry e, string previousHash, byte[] key)
    {
        var text = string.Join('|', seq.ToString(CultureInfo.InvariantCulture), at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), e.Actor, e.Action,
            e.AtmId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty, e.Reason ?? string.Empty, e.SourceIp ?? string.Empty, previousHash);
        return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    public static EjChainCheck Verify(IReadOnlyList<EjAccessRow> rows, byte[] key)
    {
        var prev = Genesis;
        long expected = 1;
        foreach (var r in rows.OrderBy(r => r.Seq))
        {
            if (r.Seq != expected) { return new EjChainCheck(false, r.Seq, r.Seq > expected ? "A row is missing before this one." : "Duplicate sequence number."); }
            if (r.PreviousHash != prev) { return new EjChainCheck(false, r.Seq, "The link to the previous row is broken."); }
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(r.RowHash), Encoding.ASCII.GetBytes(Hash(r.Seq, r.AtUtc, r.Entry, r.PreviousHash, key)))) { return new EjChainCheck(false, r.Seq, "The row was changed."); }
            prev = r.RowHash;
            expected++;
        }

        return new EjChainCheck(true, null, null);
    }
}
