using Atm360.Inventory;
using Microsoft.Data.SqlClient;

namespace Atm360.Fleet.Sql;

/// <summary>
/// Inventory in fleet.HardwareComponent, fleet.SoftwareItem and fleet.InventoryChange (db/22_Inventory.sql). A save writes the state and the changes in one transaction.
/// NOT VERIFIED against a SQL Server instance in the build environment.
/// </summary>
public sealed class SqlInventoryStore(string connectionString) : IInventoryStore
{
    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    private static DateTimeOffset U(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));

    private static DateTimeOffset? U(SqlDataReader r, int i) => r.IsDBNull(i) ? null : U(r.GetDateTime(i));

    private static string? S(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static object N(string? s) => s is null ? DBNull.Value : s;

    private const string HwSelect = """
        SELECT a.AssetUid, h.ComponentClass, h.LogicalName, h.Manufacturer, h.Model, h.SerialNumber, h.FirmwareVersion, h.FirstSeenUtc, h.LastSeenUtc, h.RemovedUtc
        FROM fleet.HardwareComponent h JOIN fleet.Asset a ON a.AssetId = h.AssetId
        """;

    private const string SwSelect = """
        SELECT a.AssetUid, s.Kind, s.Name, s.Version, s.FirstSeenUtc, s.LastSeenUtc, s.RemovedUtc
        FROM fleet.SoftwareItem s JOIN fleet.Asset a ON a.AssetId = s.AssetId
        """;

    public async Task<IReadOnlyList<HardwareComponentRecord>> HardwareAsync(Guid assetId, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return await ReadHardware(c, $"{HwSelect} WHERE a.AssetUid = @id", [new("@id", assetId)], ct);
    }

    public async Task<IReadOnlyList<SoftwareRecord>> SoftwareAsync(Guid assetId, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return await ReadSoftware(c, $"{SwSelect} WHERE a.AssetUid = @id", [new("@id", assetId)], ct);
    }

    public async Task SaveAsync(Guid assetId, InventoryDiff diff, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        int id;
        await using (var q = c.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT AssetId FROM fleet.Asset WHERE AssetUid = @u";
            q.Parameters.Add(new SqlParameter("@u", assetId));
            id = await q.ExecuteScalarAsync(ct) is int i ? i : throw new InvalidOperationException("The asset does not exist.");
        }

        foreach (var h in diff.Hardware)
        {
            await Run(c, tx, """
                UPDATE fleet.HardwareComponent SET Manufacturer = @mf, Model = @model, SerialNumber = @sn, FirmwareVersion = @fw, LastSeenUtc = @last, RemovedUtc = @rem, LogicalName = @name
                WHERE AssetId = @a AND ComponentClass = @cls AND LogicalName = @name;
                IF @@ROWCOUNT = 0
                    INSERT fleet.HardwareComponent (AssetId, ComponentClass, LogicalName, Manufacturer, Model, SerialNumber, FirmwareVersion, FirstSeenUtc, LastSeenUtc, RemovedUtc)
                    VALUES (@a, @cls, @name, @mf, @model, @sn, @fw, @first, @last, @rem);
                """,
                [new("@a", id), new("@cls", (byte)h.Class), new("@name", h.LogicalName), new("@mf", N(h.Manufacturer)), new("@model", N(h.Model)), new("@sn", N(h.SerialNumber)), new("@fw", N(h.FirmwareVersion)),
                 new("@first", h.FirstSeenUtc.UtcDateTime), new("@last", h.LastSeenUtc.UtcDateTime), new("@rem", h.RemovedUtc is null ? DBNull.Value : h.RemovedUtc.Value.UtcDateTime)], ct);
        }

        foreach (var s in diff.Software)
        {
            await Run(c, tx, """
                UPDATE fleet.SoftwareItem SET Version = @ver, LastSeenUtc = @last, RemovedUtc = @rem WHERE AssetId = @a AND Kind = @kind AND Name = @name;
                IF @@ROWCOUNT = 0
                    INSERT fleet.SoftwareItem (AssetId, Kind, Name, Version, FirstSeenUtc, LastSeenUtc, RemovedUtc) VALUES (@a, @kind, @name, @ver, @first, @last, @rem);
                """,
                [new("@a", id), new("@kind", (byte)s.Kind), new("@name", s.Name), new("@ver", N(s.Version)), new("@first", s.FirstSeenUtc.UtcDateTime), new("@last", s.LastSeenUtc.UtcDateTime),
                 new("@rem", s.RemovedUtc is null ? DBNull.Value : s.RemovedUtc.Value.UtcDateTime)], ct);
        }

        foreach (var ch in diff.Changes)
        {
            await Run(c, tx, "INSERT fleet.InventoryChange (AssetId, AtUtc, ChangeType, Subject, OldValue, NewValue) VALUES (@a, @at, @type, @subject, @old, @new)",
                [new("@a", id), new("@at", ch.AtUtc.UtcDateTime), new("@type", (byte)ch.Type), new("@subject", Cut(ch.Subject)), new("@old", N(Cut(ch.OldValue))), new("@new", N(Cut(ch.NewValue)))], ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<InventoryChange>> ChangesAsync(Guid assetId, int take, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT TOP ({Math.Clamp(take, 1, 500)}) i.AtUtc, i.ChangeType, i.Subject, i.OldValue, i.NewValue
            FROM fleet.InventoryChange i JOIN fleet.Asset a ON a.AssetId = i.AssetId WHERE a.AssetUid = @id ORDER BY i.ChangeId DESC
            """;
        cmd.Parameters.Add(new SqlParameter("@id", assetId));
        var l = new List<InventoryChange>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new InventoryChange(assetId, U(r.GetDateTime(0)), (InventoryChangeType)r.GetByte(1), r.GetString(2), S(r, 3), S(r, 4)));
        }

        return l;
    }

    public async Task<IReadOnlyList<SoftwareRecord>> SoftwareForAssetsAsync(IReadOnlyCollection<Guid> assetIds, SoftwareKind kind, string name, CancellationToken ct)
    {
        var all = new List<SoftwareRecord>();
        await using var c = await OpenAsync(ct);
        foreach (var chunk in assetIds.Chunk(1000))
        {
            var ps = new List<SqlParameter> { new("@kind", (byte)kind), new("@name", name) };
            ps.AddRange(chunk.Select((g, i) => new SqlParameter($"@p{i}", g)));
            all.AddRange(await ReadSoftware(c, $"{SwSelect} WHERE s.Kind = @kind AND s.Name = @name AND s.RemovedUtc IS NULL AND a.AssetUid IN ({string.Join(",", chunk.Select((_, i) => $"@p{i}"))})", ps, ct));
        }

        return all;
    }

    public async Task<IReadOnlyList<HardwareComponentRecord>> HardwareForAssetsAsync(IReadOnlyCollection<Guid> assetIds, CancellationToken ct)
    {
        var all = new List<HardwareComponentRecord>();
        await using var c = await OpenAsync(ct);
        foreach (var chunk in assetIds.Chunk(1000))
        {
            var ps = chunk.Select((g, i) => new SqlParameter($"@p{i}", g)).ToList();
            all.AddRange(await ReadHardware(c, $"{HwSelect} WHERE h.RemovedUtc IS NULL AND a.AssetUid IN ({string.Join(",", chunk.Select((_, i) => $"@p{i}"))})", ps, ct));
        }

        return all;
    }

    private static string? Cut(string? s) => s is { Length: > 200 } ? s[..200] : s;

    private static async Task Run(SqlConnection c, SqlTransaction tx, string sql, SqlParameter[] ps, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddRange(ps);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<List<HardwareComponentRecord>> ReadHardware(SqlConnection c, string sql, IEnumerable<SqlParameter> ps, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddRange(ps.ToArray());
        var l = new List<HardwareComponentRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new HardwareComponentRecord(r.GetGuid(0), (ComponentClass)r.GetByte(1), r.GetString(2), S(r, 3), S(r, 4), S(r, 5), S(r, 6), U(r.GetDateTime(7)), U(r.GetDateTime(8)), U(r, 9)));
        }

        return l;
    }

    private static async Task<List<SoftwareRecord>> ReadSoftware(SqlConnection c, string sql, IEnumerable<SqlParameter> ps, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddRange(ps.ToArray());
        var l = new List<SoftwareRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new SoftwareRecord(r.GetGuid(0), (SoftwareKind)r.GetByte(1), r.GetString(2), S(r, 3), U(r.GetDateTime(4)), U(r.GetDateTime(5)), U(r, 6)));
        }

        return l;
    }
}
