using Atm360.AssetManagement;
using Atm360.CertificateManagement;
using Microsoft.Data.SqlClient;

namespace Atm360.Fleet.Sql;

/// <summary>Certificate register in fleet.Certificate and fleet.CertificateRenewal (db/24_Certificates.sql). Public facts only. NOT VERIFIED against a SQL Server instance in the build environment.</summary>
public sealed class SqlCertificateStore(string connectionString) : ICertificateStore
{
    private const string CertSelect = """
        SELECT c.CertId, c.CertUid, c.BankCode, c.RegionCode, c.VendorType, c.AssetUid, c.TerminalId, c.Purpose, c.Thumbprint, c.Subject, c.Issuer, c.SerialNumber, c.NotBeforeUtc, c.NotAfterUtc,
               c.KeyAlgorithm, c.KeySizeBits, c.State, c.StateReason, c.FirstSeenUtc, c.LastSeenUtc, c.Source, c.Revision
        FROM fleet.Certificate c
        """;

    private const string RenewalSelect = """
        SELECT r.RenewalUid, k.CertUid, r.TerminalId, r.Purpose, r.State, r.RequestedBy, r.Note, r.CreatedUtc, r.CompletedUtc, r.ReplacementThumbprint, r.Revision
        FROM fleet.CertificateRenewal r JOIN fleet.Certificate k ON k.CertId = r.CertId
        """;

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    private static object N(string? s) => s is null ? DBNull.Value : s;

    private static DateTimeOffset U(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));

    private static string? S(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    public async Task<CertificateRecord?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await ReadCerts(c, $"{CertSelect} WHERE c.CertUid = @id", [new("@id", id)], ct)).FirstOrDefault();
    }

    public async Task<CertificateRecord?> FindByThumbprintAsync(string thumbprint, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await ReadCerts(c, $"{CertSelect} WHERE c.Thumbprint = @t", [new("@t", thumbprint)], ct)).FirstOrDefault();
    }

    public async Task<IReadOnlyList<CertificateRecord>> ActiveForAsync(string terminalId, CertificatePurpose purpose, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return await ReadCerts(c, $"{CertSelect} WHERE c.TerminalId = @t AND c.Purpose = @p AND c.State = 1", [new("@t", terminalId), new("@p", (byte)purpose)], ct);
    }

    public async Task<CertStoreOutcome> ApplyAsync(ObservationWrite w, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        try
        {
            if (w.Add is { } add)
            {
                await using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT fleet.Certificate (CertUid, BankCode, RegionCode, VendorType, AssetUid, TerminalId, Purpose, Thumbprint, Subject, Issuer, SerialNumber, NotBeforeUtc, NotAfterUtc, KeyAlgorithm, KeySizeBits, State, StateReason, FirstSeenUtc, LastSeenUtc, Source, Revision)
                    VALUES (@uid, @bank, @region, @vendor, @asset, @terminal, @purpose, @thumb, @subject, @issuer, @serial, @nb, @na, @alg, @bits, @state, @reason, @first, @last, @source, @rev)
                    """;
                cmd.Parameters.AddRange(Bind(add));
                await cmd.ExecuteNonQueryAsync(ct);
            }

            var updates = new List<(CertificateRecord Rec, long Rev)>();
            if (w.Update is { } u)
            {
                updates.Add((u.Rec, u.ExpectedRevision));
            }

            updates.AddRange(w.Others.Select(x => (x.Rec, x.ExpectedRevision)));
            foreach (var (rec, rev) in updates)
            {
                if (!await UpdateCertAsync(c, tx, rec, rev, ct))
                {
                    await tx.RollbackAsync(ct);
                    return CertStoreOutcome.VersionConflict;
                }
            }

            foreach (var (rec, rev) in w.Renewals)
            {
                if (!await UpdateRenewalAsync(c, tx, rec, rev, ct))
                {
                    await tx.RollbackAsync(ct);
                    return CertStoreOutcome.VersionConflict;
                }
            }

            await tx.CommitAsync(ct);
            return CertStoreOutcome.Ok;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            await tx.RollbackAsync(ct);
            return CertStoreOutcome.Duplicate;
        }
    }

    public async Task<CertStoreOutcome> ReplaceAsync(CertificateRecord rec, long expectedRevision, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        if (await UpdateCertAsync(c, tx, rec, expectedRevision, ct))
        {
            await tx.CommitAsync(ct);
            return CertStoreOutcome.Ok;
        }

        await using var q = c.CreateCommand();
        q.Transaction = tx;
        q.CommandText = "SELECT 1 FROM fleet.Certificate WHERE CertUid = @uid";
        q.Parameters.Add(new SqlParameter("@uid", rec.Id));
        var exists = await q.ExecuteScalarAsync(ct) is not null;
        await tx.RollbackAsync(ct);
        return exists ? CertStoreOutcome.VersionConflict : CertStoreOutcome.NotFound;
    }

    private static async Task<bool> UpdateCertAsync(SqlConnection c, SqlTransaction tx, CertificateRecord rec, long expected, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE fleet.Certificate SET State = @state, StateReason = @reason, LastSeenUtc = @last, Revision = @rev WHERE CertUid = @uid AND Revision = @expected";
        cmd.Parameters.AddRange([new("@state", (byte)rec.State), new("@reason", N(rec.StateReason)), new("@last", rec.LastSeenUtc.UtcDateTime), new("@rev", rec.Revision), new("@uid", rec.Id), new("@expected", expected)]);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    private static async Task<bool> UpdateRenewalAsync(SqlConnection c, SqlTransaction? tx, RenewalRequest r, long expected, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE fleet.CertificateRenewal SET State = @state, CompletedUtc = @done, ReplacementThumbprint = @repl, Revision = @rev WHERE RenewalUid = @uid AND Revision = @expected";
        cmd.Parameters.AddRange([new("@state", (byte)r.State), new("@done", r.CompletedUtc is null ? DBNull.Value : (object)r.CompletedUtc.Value.UtcDateTime), new("@repl", N(r.ReplacementThumbprint)), new("@rev", r.Revision), new("@uid", r.Id), new("@expected", expected)]);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    private static SqlParameter[] Bind(CertificateRecord x) =>
    [
        new("@uid", x.Id), new("@bank", x.BankCode), new("@region", x.RegionCode), new("@vendor", x.Vendor is null ? DBNull.Value : (object)(byte)x.Vendor.Value), new("@asset", x.AssetId is null ? DBNull.Value : (object)x.AssetId.Value),
        new("@terminal", N(x.TerminalId)), new("@purpose", (byte)x.Purpose), new("@thumb", x.Thumbprint), new("@subject", x.Subject), new("@issuer", x.Issuer), new("@serial", x.SerialNumber),
        new("@nb", x.NotBeforeUtc.UtcDateTime), new("@na", x.NotAfterUtc.UtcDateTime), new("@alg", x.KeyAlgorithm), new("@bits", x.KeySizeBits), new("@state", (byte)x.State), new("@reason", N(x.StateReason)),
        new("@first", x.FirstSeenUtc.UtcDateTime), new("@last", x.LastSeenUtc.UtcDateTime), new("@source", x.Source), new("@rev", x.Revision),
    ];

    public async Task<IReadOnlyList<CertificateRecord>> QueryAsync(CertificateQuery q, FleetScope scope, int limit, CancellationToken ct)
    {
        var where = new List<string> { "c.CertId > @after" };
        var ps = new List<SqlParameter> { new("@after", q.AfterSeq) };
        AddIn(where, ps, "c.BankCode", "sb", scope.Banks?.Select(b => b.ToUpperInvariant()).ToHashSet());
        AddIn(where, ps, "c.RegionCode", "sr", scope.Regions);
        if (scope.Vendors is { } vs)
        {
            // A certificate with no vendor counts as Unknown, as the in-memory store does.
            if (vs.Count == 0)
            {
                where.Add("1 = 0");
            }
            else
            {
                var names = new List<string>();
                foreach (var v in vs)
                {
                    var n = $"@sv{names.Count}";
                    names.Add(n);
                    ps.Add(new SqlParameter(n, (byte)v));
                }

                where.Add($"ISNULL(c.VendorType, 0) IN ({string.Join(", ", names)})");
            }
        }

        if (q.BankCode is not null)
        {
            where.Add("c.BankCode = @bank");
            ps.Add(new("@bank", q.BankCode.ToUpperInvariant()));
        }

        if (q.RegionCode is not null)
        {
            where.Add("c.RegionCode = @region");
            ps.Add(new("@region", q.RegionCode));
        }

        if (q.TerminalId is not null)
        {
            where.Add("c.TerminalId = @terminal");
            ps.Add(new("@terminal", q.TerminalId));
        }

        if (q.Purpose is { } p)
        {
            where.Add("c.Purpose = @purpose");
            ps.Add(new("@purpose", (byte)p));
        }

        if (q.State is { } s)
        {
            where.Add("c.State = @state");
            ps.Add(new("@state", (byte)s));
        }

        if (q.ExpiresBefore is { } e)
        {
            where.Add("c.NotAfterUtc <= @exp");
            ps.Add(new("@exp", e.UtcDateTime));
        }

        ps.Add(new("@limit", limit));
        await using var c = await OpenAsync(ct);
        return await ReadCerts(c, $"{CertSelect} WHERE {string.Join(" AND ", where)} ORDER BY c.CertId OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY", ps, ct);
    }

    private static void AddIn(List<string> where, List<SqlParameter> ps, string column, string prefix, IReadOnlySet<string>? values)
    {
        if (values is null)
        {
            return;
        }

        if (values.Count == 0)
        {
            where.Add("1 = 0");   // an empty scope sees nothing
            return;
        }

        var names = new List<string>();
        foreach (var v in values)
        {
            var n = $"@{prefix}{names.Count}";
            names.Add(n);
            ps.Add(new SqlParameter(n, v));
        }

        where.Add($"{column} IN ({string.Join(", ", names)})");
    }

    public async Task<RenewalRequest?> GetRenewalAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return (await ReadRenewals(c, $"{RenewalSelect} WHERE r.RenewalUid = @id", [new("@id", id)], ct)).FirstOrDefault();
    }

    public async Task<IReadOnlyList<RenewalRequest>> OpenRenewalsForAsync(string? terminalId, CertificatePurpose purpose, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return await ReadRenewals(c, $"{RenewalSelect} WHERE r.State IN (1, 2) AND r.Purpose = @p AND ((@t IS NULL AND r.TerminalId IS NULL) OR r.TerminalId = @t)", [new("@p", (byte)purpose), new("@t", N(terminalId))], ct);
    }

    public async Task<IReadOnlyList<RenewalRequest>> ListRenewalsAsync(RenewalState? state, int limit, CancellationToken ct)
    {
        var ps = new List<SqlParameter> { new("@limit", limit) };
        var where = string.Empty;
        if (state is { } st)
        {
            where = "WHERE r.State = @state";
            ps.Add(new("@state", (byte)st));
        }

        await using var c = await OpenAsync(ct);
        return await ReadRenewals(c, $"{RenewalSelect} {where} ORDER BY r.RenewalId DESC OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY", ps, ct);
    }

    public async Task<CertStoreOutcome> AddRenewalAsync(RenewalRequest r, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT fleet.CertificateRenewal (RenewalUid, CertId, TerminalId, Purpose, State, RequestedBy, Note, CreatedUtc, CompletedUtc, ReplacementThumbprint, Revision)
            SELECT @uid, CertId, @terminal, @purpose, @state, @by, @note, @created, NULL, NULL, @rev FROM fleet.Certificate WHERE CertUid = @cert
            """;
        cmd.Parameters.AddRange([new("@uid", r.Id), new("@cert", r.CertificateId), new("@terminal", N(r.TerminalId)), new("@purpose", (byte)r.Purpose), new("@state", (byte)r.State), new("@by", r.RequestedBy),
            new("@note", N(r.Note)), new("@created", r.CreatedUtc.UtcDateTime), new("@rev", r.Revision)]);
        try
        {
            return await cmd.ExecuteNonQueryAsync(ct) == 1 ? CertStoreOutcome.Ok : CertStoreOutcome.NotFound;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            return CertStoreOutcome.Duplicate;
        }
    }

    public async Task<CertStoreOutcome> ReplaceRenewalAsync(RenewalRequest r, long expectedRevision, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        return await UpdateRenewalAsync(c, null, r, expectedRevision, ct) ? CertStoreOutcome.Ok : CertStoreOutcome.VersionConflict;
    }

    private static async Task<List<CertificateRecord>> ReadCerts(SqlConnection c, string sql, IEnumerable<SqlParameter> ps, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddRange(ps.ToArray());
        var l = new List<CertificateRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new CertificateRecord
            {
                Seq = r.GetInt64(0), Id = r.GetGuid(1), BankCode = r.GetString(2), RegionCode = r.GetString(3), Vendor = r.IsDBNull(4) ? null : (FleetVendor)r.GetByte(4), AssetId = r.IsDBNull(5) ? null : r.GetGuid(5),
                TerminalId = S(r, 6), Purpose = (CertificatePurpose)r.GetByte(7), Thumbprint = r.GetString(8), Subject = r.GetString(9), Issuer = r.GetString(10), SerialNumber = r.GetString(11),
                NotBeforeUtc = U(r.GetDateTime(12)), NotAfterUtc = U(r.GetDateTime(13)), KeyAlgorithm = r.GetString(14), KeySizeBits = r.GetInt32(15), State = (CertificateState)r.GetByte(16), StateReason = S(r, 17),
                FirstSeenUtc = U(r.GetDateTime(18)), LastSeenUtc = U(r.GetDateTime(19)), Source = r.GetString(20), Revision = r.GetInt64(21),
            });
        }

        return l;
    }

    private static async Task<List<RenewalRequest>> ReadRenewals(SqlConnection c, string sql, IEnumerable<SqlParameter> ps, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddRange(ps.ToArray());
        var l = new List<RenewalRequest>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new RenewalRequest
            {
                Id = r.GetGuid(0), CertificateId = r.GetGuid(1), TerminalId = S(r, 2), Purpose = (CertificatePurpose)r.GetByte(3), State = (RenewalState)r.GetByte(4), RequestedBy = r.GetString(5), Note = S(r, 6),
                CreatedUtc = U(r.GetDateTime(7)), CompletedUtc = r.IsDBNull(8) ? null : U(r.GetDateTime(8)), ReplacementThumbprint = S(r, 9), Revision = r.GetInt64(10),
            });
        }

        return l;
    }
}
