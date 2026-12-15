using System.Security.Cryptography;
using System.Text;

namespace Atm360.RemoteOperations;

public sealed record AuditRow(long Seq, DateTimeOffset AtUtc, AuditEntry Entry, string PreviousHash, string RowHash);

public interface IAuditSink
{
    /// <summary>The last row, or null for an empty trail.</summary>
    Task<AuditRow?> HeadAsync(CancellationToken ct);

    /// <summary>Appends a row only if its <see cref="AuditRow.PreviousHash"/> equals the current head's hash; returns false otherwise so the caller can re-read the head and retry.</summary>
    Task<bool> TryAppendAsync(AuditRow row, CancellationToken ct);

    Task<IReadOnlyList<AuditRow>> ReadAllAsync(CancellationToken ct);
}

public sealed record ChainVerification(bool Intact, long? BrokenAtSeq, string? Problem);

/// <summary>
/// Hash-chained audit trail. Each row's hash is an HMAC over the row's content and the previous row's hash, with a key the database never sees. Changing,
/// deleting, inserting or reordering a row breaks the chain from that point; someone with database access but not the key cannot repair it.
/// </summary>
public sealed class HashChainAuditService(IAuditSink sink, byte[] hmacKey, TimeProvider time) : ICommandAuditService
{
    public const string GenesisHash = "0000000000000000000000000000000000000000000000000000000000000000";

    public async Task AppendAsync(AuditEntry entry, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var head = await sink.HeadAsync(ct);
            var row = Seal(head?.Seq + 1 ?? 1, time.GetUtcNow(), entry, head?.RowHash ?? GenesisHash, hmacKey);
            if (await sink.TryAppendAsync(row, ct))
            {
                return;
            }
        }

        throw new InvalidOperationException("The audit trail is too contended to append to; the operation is refused rather than left unaudited.");
    }

    public async Task<ChainVerification> VerifyAsync(CancellationToken ct) => Verify(await sink.ReadAllAsync(ct), hmacKey);

    internal static AuditRow Seal(long seq, DateTimeOffset at, AuditEntry e, string previousHash, byte[] key)
    {
        // ops.CommandAudit.AtUtc is DATETIME2(3). Hashing the full 100 ns clock reading would make every row fail verification after a round trip through SQL Server,
        // so the time is cut to whole milliseconds before it is hashed and stored (found by running the SQL-backed tests against SQL Server in Phase S3).
        at = new DateTimeOffset(at.UtcDateTime.Ticks - (at.UtcDateTime.Ticks % TimeSpan.TicksPerMillisecond), TimeSpan.Zero);
        var hash = Hash(seq, at, e, previousHash, key);
        return new AuditRow(seq, at, e, previousHash, hash);
    }

    public static ChainVerification Verify(IReadOnlyList<AuditRow> rows, byte[] key)
    {
        var prev = GenesisHash;
        long expected = 1;
        foreach (var r in rows.OrderBy(r => r.Seq))
        {
            if (r.Seq != expected)
            {
                return new ChainVerification(false, r.Seq, r.Seq > expected ? "A row is missing before this one." : "Duplicate sequence number.");
            }

            if (!string.Equals(r.PreviousHash, prev, StringComparison.Ordinal))
            {
                return new ChainVerification(false, r.Seq, "The row does not follow the previous row.");
            }

            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(r.Seq, r.AtUtc, r.Entry, r.PreviousHash, key)), Encoding.ASCII.GetBytes(r.RowHash)))
            {
                return new ChainVerification(false, r.Seq, "The row content does not match its hash.");
            }

            prev = r.RowHash;
            expected++;
        }

        return new ChainVerification(true, null, null);
    }

    private static string Hash(long seq, DateTimeOffset at, AuditEntry e, string previousHash, byte[] key)
    {
        var sb = new StringBuilder();
        void F(string v) => sb.Append(v.Length).Append(':').Append(v).Append('|');
        F(seq.ToString(System.Globalization.CultureInfo.InvariantCulture));
        F(at.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        F(e.Action);
        F(e.Actor);
        F(e.ActorType);
        F(e.CorrelationId.ToString("N"));
        F(e.CommandId?.ToString("N") ?? string.Empty);
        F(e.TerminalId ?? string.Empty);
        F(e.Detail ?? string.Empty);
        F(e.SourceIp ?? string.Empty);
        F(previousHash);
        return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }
}

/// <summary>For tests and development.</summary>
public sealed class InMemoryAuditSink : IAuditSink
{
    private readonly List<AuditRow> _rows = [];
    private readonly Lock _gate = new();

    public Task<AuditRow?> HeadAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_rows.Count == 0 ? null : _rows[^1]);
        }
    }

    public Task<bool> TryAppendAsync(AuditRow row, CancellationToken ct)
    {
        lock (_gate)
        {
            var headHash = _rows.Count == 0 ? HashChainAuditService.GenesisHash : _rows[^1].RowHash;
            if (row.PreviousHash != headHash || row.Seq != _rows.Count + 1)
            {
                return Task.FromResult(false);
            }

            _rows.Add(row);
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<AuditRow>> ReadAllAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<AuditRow>>([.. _rows]);
        }
    }

    /// <summary>Test hook: replaces a row without fixing its hash, the way an attacker with database access would.</summary>
    public void TamperForTest(int index, AuditRow replacement)
    {
        lock (_gate)
        {
            _rows[index] = replacement;
        }
    }

    public void RemoveForTest(int index)
    {
        lock (_gate)
        {
            _rows.RemoveAt(index);
        }
    }
}
