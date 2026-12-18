using Atm360.FileTransfer;
using Microsoft.Data.SqlClient;

namespace Atm360.CommandGateway;

/// <summary>
/// ops.FileTransfer (db/32_RemoteOps_EJ.sql). Rows are never deleted by this class and never updated once Completed or Canceled. NOT VERIFIED against a SQL Server in this
/// repository's build environment: apply the script to a copy first and run one real transfer.
/// </summary>
public sealed class SqlTransferLog(string connectionString) : ITransferLog
{
    private async Task<int> RunAsync(string sql, Action<SqlParameterCollection> bind, CancellationToken ct)
    {
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        bind(cmd.Parameters);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public Task BeginAsync(TransferRecord r, CancellationToken ct) => RunAsync("""
        UPDATE ops.FileTransfer SET Attempts = Attempts + 1, State = 2, UpdatedUtc = @now, Error = NULL, Version = Version + 1
        WHERE TransferId = @id AND State NOT IN (4, 6);
        IF @@ROWCOUNT = 0 AND NOT EXISTS (SELECT 1 FROM ops.FileTransfer WHERE TransferId = @id)
            INSERT ops.FileTransfer (TransferId, CommandId, AtmId, Direction, RootId, RelativeName, SizeBytes, ChunkSize, ConfirmedOffset, Sha256, State, Attempts, StartedUtc, UpdatedUtc)
            VALUES (@id, @cmd, @atm, @dir, @root, @name, @size, @chunk, @off, @sha, 2, 1, @now, @now);
        """, p =>
    {
        p.Add(new SqlParameter("@id", r.TransferId));
        p.Add(new SqlParameter("@cmd", r.CommandId));
        p.Add(new SqlParameter("@atm", r.AtmId));
        p.Add(new SqlParameter("@dir", (byte)r.Direction));
        p.Add(new SqlParameter("@root", r.RootId));
        p.Add(new SqlParameter("@name", r.RelativeName));
        p.Add(new SqlParameter("@size", r.SizeBytes));
        p.Add(new SqlParameter("@chunk", r.ChunkSize));
        p.Add(new SqlParameter("@off", r.ConfirmedOffset));
        p.Add(new SqlParameter("@sha", (object?)r.Sha256 ?? DBNull.Value));
        p.Add(new SqlParameter("@now", r.UpdatedUtc.UtcDateTime));
    }, ct);

    public Task ProgressAsync(Guid transferId, long confirmedOffset, DateTimeOffset now, CancellationToken ct) => RunAsync(
        "UPDATE ops.FileTransfer SET ConfirmedOffset = @off, UpdatedUtc = @now WHERE TransferId = @id AND State = 2 AND @off >= ConfirmedOffset AND @off <= SizeBytes",
        p =>
        {
            p.Add(new SqlParameter("@id", transferId));
            p.Add(new SqlParameter("@off", confirmedOffset));
            p.Add(new SqlParameter("@now", now.UtcDateTime));
        }, ct);

    public Task FinishAsync(Guid transferId, TransferState state, string? sha256, string? error, DateTimeOffset now, CancellationToken ct) => RunAsync("""
        UPDATE ops.FileTransfer SET State = @state, Sha256 = COALESCE(@sha, Sha256), Error = @err, UpdatedUtc = @now, CompletedUtc = @now,
               ConfirmedOffset = CASE WHEN @state = 4 THEN SizeBytes ELSE ConfirmedOffset END, Version = Version + 1
        WHERE TransferId = @id AND State NOT IN (4, 6)
        """, p =>
    {
        p.Add(new SqlParameter("@id", transferId));
        p.Add(new SqlParameter("@state", (byte)state));
        p.Add(new SqlParameter("@sha", (object?)sha256 ?? DBNull.Value));
        p.Add(new SqlParameter("@err", error is null ? DBNull.Value : error.Length > 500 ? error[..500] : error));
        p.Add(new SqlParameter("@now", now.UtcDateTime));
    }, ct);

    public Task<int> SweepAbandonedAsync(DateTimeOffset idleSince, DateTimeOffset now, CancellationToken ct) => RunAsync(
        "UPDATE ops.FileTransfer SET State = 5, Error = N'Abandoned: no progress.', UpdatedUtc = @now, CompletedUtc = @now, Version = Version + 1 WHERE State IN (1, 2) AND UpdatedUtc < @idle",
        p =>
        {
            p.Add(new SqlParameter("@now", now.UtcDateTime));
            p.Add(new SqlParameter("@idle", idleSince.UtcDateTime));
        }, ct);

    public Task<IReadOnlyList<TransferRecord>> ListAsync(string? terminalId, int take, CancellationToken ct) => QueryAsync(terminalId, null, take, ct);

    public async Task<TransferRecord?> GetAsync(Guid transferId, CancellationToken ct) => (await QueryAsync(null, transferId, 1, ct)).FirstOrDefault();

    private async Task<IReadOnlyList<TransferRecord>> QueryAsync(string? terminalId, Guid? transferId, int take, CancellationToken ct)
    {
        await using var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT TOP (@take) f.TransferId, f.CommandId, f.AtmId, a.TerminalId, f.Direction, f.RootId, f.RelativeName, f.SizeBytes, f.ChunkSize, f.ConfirmedOffset, f.Sha256, f.State, f.Attempts, f.StartedUtc, f.UpdatedUtc, f.CompletedUtc, f.Error
            FROM ops.FileTransfer f JOIN core.ATM a ON a.AtmId = f.AtmId
            WHERE (@t IS NULL OR a.TerminalId = @t) AND (@id IS NULL OR f.TransferId = @id)
            ORDER BY f.StartedUtc DESC
            """;
        cmd.Parameters.Add(new SqlParameter("@take", Math.Clamp(take, 1, 500)));
        cmd.Parameters.Add(new SqlParameter("@t", (object?)terminalId ?? DBNull.Value));
        cmd.Parameters.Add(new SqlParameter("@id", transferId is null ? DBNull.Value : transferId.Value));
        var list = new List<TransferRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            DateTimeOffset U(int i) => new(DateTime.SpecifyKind(r.GetDateTime(i), DateTimeKind.Utc));
            list.Add(new TransferRecord(r.GetGuid(0), r.GetGuid(1), r.GetInt32(2), r.GetString(3), (TransferDirection)r.GetByte(4), r.GetString(5), r.GetString(6), r.GetInt64(7), r.GetInt32(8), r.GetInt64(9),
                r.IsDBNull(10) ? null : r.GetString(10).Trim(), (TransferState)r.GetByte(11), r.GetInt32(12), U(13), U(14), r.IsDBNull(15) ? null : U(15), r.IsDBNull(16) ? null : r.GetString(16)));
        }

        return list;
    }
}
