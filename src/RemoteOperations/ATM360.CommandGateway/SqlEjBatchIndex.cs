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
