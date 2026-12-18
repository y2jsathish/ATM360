using Atm360.Ej;
using Microsoft.Data.SqlClient;

namespace Atm360.CommandGateway;

/// <summary>
/// ej.Batch (db/35_EjBatch.sql). NOT VERIFIED against a SQL Server in this repository's build environment: apply the script to a copy first and run a real batch through.
/// The unique key (AtmId, RootId, SourceFileName, Sequence) is the final duplicate guard.
/// </summary>
public sealed class SqlEjBatchIndex(string connectionString) : IEjBatchIndex
{
    private const int UniqueViolation = 2627;

    public async Task<long> LastSequenceAsync(string terminalId, EjSource source, CancellationToken ct)
    {
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT ISNULL(MAX(b.Sequence), 0)
            FROM ej.Batch b JOIN core.ATM a ON a.AtmId = b.AtmId
            WHERE a.TerminalId = @t AND b.RootId = @r AND b.SourceFileName = @f
            """;
        cmd.Parameters.Add(new SqlParameter("@t", terminalId));
        cmd.Parameters.Add(new SqlParameter("@r", source.RootId));
        cmd.Parameters.Add(new SqlParameter("@f", source.Name));
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task<bool> TryAddAsync(EjStoredBatch b, bool gapBefore, CancellationToken ct)
    {
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT ej.Batch (AtmId, TerminalId, RootId, SourceFileName, Epoch, Sequence, StartOffset, EndOffset, Sha256, Masked, BlobId, KeyId, GapBefore, ReceivedUtc)
            SELECT a.AtmId, a.TerminalId, @r, @f, @e, @s, @so, @eo, @h, @m, @blob, @k, @g, @at
            FROM core.ATM a WHERE a.TerminalId = @t
            """;
        cmd.Parameters.Add(new SqlParameter("@t", b.TerminalId));
        cmd.Parameters.Add(new SqlParameter("@r", b.Source.RootId));
        cmd.Parameters.Add(new SqlParameter("@f", b.Source.Name));
        cmd.Parameters.Add(new SqlParameter("@e", b.Epoch));
        cmd.Parameters.Add(new SqlParameter("@s", b.Sequence));
        cmd.Parameters.Add(new SqlParameter("@so", b.StartOffset));
        cmd.Parameters.Add(new SqlParameter("@eo", b.EndOffset));
        cmd.Parameters.Add(new SqlParameter("@h", b.Sha256));
        cmd.Parameters.Add(new SqlParameter("@m", b.Masked));
        cmd.Parameters.Add(new SqlParameter("@blob", b.BlobId));
        cmd.Parameters.Add(new SqlParameter("@k", b.KeyId));
        cmd.Parameters.Add(new SqlParameter("@g", gapBefore));
        cmd.Parameters.Add(new SqlParameter("@at", b.ReceivedUtc.UtcDateTime));
        try
        {
            if (await cmd.ExecuteNonQueryAsync(ct) == 0) { throw new InvalidOperationException("The terminal is not registered."); }
            return true;
        }
        catch (SqlException e) when (e.Number is UniqueViolation or 2601)
        {
            return false;
        }
    }
}

/// <summary>Read side for the portal. NOT VERIFIED against a SQL Server in this repository's build environment.</summary>
public sealed class SqlEjCatalog(string connectionString) : IEjCatalog
{
    public async Task<IReadOnlyList<EjSourceSummary>> ListSourcesAsync(string? terminalId, int take, CancellationToken ct)
    {
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT TOP (@take) b.TerminalId, b.RootId, b.SourceFileName, COUNT_BIG(*), MAX(b.Sequence), SUM(b.EndOffset - b.StartOffset), SUM(CASE WHEN b.GapBefore = 1 THEN 1 ELSE 0 END), MAX(b.ReceivedUtc)
            FROM ej.Batch b
            WHERE (@t IS NULL OR b.TerminalId = @t)
            GROUP BY b.TerminalId, b.RootId, b.SourceFileName
            ORDER BY MAX(b.ReceivedUtc) DESC
            """;
        cmd.Parameters.Add(new SqlParameter("@take", Math.Clamp(take, 1, 500)));
        cmd.Parameters.Add(new SqlParameter("@t", (object?)terminalId ?? DBNull.Value));
        var list = new List<EjSourceSummary>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new EjSourceSummary(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt32(6), new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(7), DateTimeKind.Utc))));
        }

        return list;
    }
}
