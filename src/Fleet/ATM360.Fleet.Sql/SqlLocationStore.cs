using Atm360.AssetManagement;
using Microsoft.Data.SqlClient;

namespace Atm360.Fleet.Sql;

/// <summary>Banks, regions and sites in fleet.Bank, fleet.Region and fleet.Site. NOT VERIFIED against a SQL Server instance in the build environment.</summary>
public sealed class SqlLocationStore(string connectionString) : ILocationStore
{
    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new SqlConnection(connectionString);
        await c.OpenAsync(ct);
        return c;
    }

    private static string? S(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    public async Task<IReadOnlyList<Bank>> BanksAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT BankCode, Name, IsActive FROM fleet.Bank ORDER BY BankCode";
        var l = new List<Bank>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            l.Add(new Bank(r.GetString(0), r.GetString(1), r.GetBoolean(2)));
        }

        return l;
    }

    public async Task<IReadOnlyList<Region>> RegionsAsync(string bankCode, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT b.BankCode, r.RegionCode, r.Name, r.IsActive FROM fleet.Region r JOIN fleet.Bank b ON b.BankId = r.BankId WHERE b.BankCode = @b ORDER BY r.RegionCode";
        cmd.Parameters.Add(new SqlParameter("@b", bankCode));
        var l = new List<Region>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            l.Add(new Region(rd.GetString(0), rd.GetString(1), rd.GetString(2), rd.GetBoolean(3)));
        }

        return l;
    }

    public async Task<IReadOnlyList<Site>> SitesAsync(string bankCode, string? regionCode, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT b.BankCode, r.RegionCode, s.SiteCode, s.Name, s.City, s.Country, s.Latitude, s.Longitude, s.IsActive
            FROM fleet.Site s JOIN fleet.Bank b ON b.BankId = s.BankId JOIN fleet.Region r ON r.RegionId = s.RegionId
            WHERE b.BankCode = @b AND (@r IS NULL OR r.RegionCode = @r) ORDER BY s.SiteCode
            """;
        cmd.Parameters.Add(new SqlParameter("@b", bankCode));
        cmd.Parameters.Add(new SqlParameter("@r", (object?)regionCode ?? DBNull.Value));
        var l = new List<Site>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            l.Add(new Site(rd.GetString(0), rd.GetString(1), rd.GetString(2), rd.GetString(3), S(rd, 4), rd.IsDBNull(5) ? null : rd.GetString(5).Trim(), rd.IsDBNull(6) ? null : (double)rd.GetDecimal(6), rd.IsDBNull(7) ? null : (double)rd.GetDecimal(7), rd.GetBoolean(8)));
        }

        return l;
    }

    public Task<bool> AddBankAsync(Bank bank, CancellationToken ct) =>
        Exec("INSERT fleet.Bank (BankCode, Name, IsActive) VALUES (@code, @name, @active)", [new("@code", bank.Code.ToUpperInvariant()), new("@name", bank.Name), new("@active", bank.IsActive)], ct);

    public Task<bool> AddRegionAsync(Region region, CancellationToken ct) =>
        Exec("INSERT fleet.Region (BankId, RegionCode, Name, IsActive) SELECT BankId, @code, @name, @active FROM fleet.Bank WHERE BankCode = @bank",
            [new("@bank", region.BankCode), new("@code", region.Code), new("@name", region.Name), new("@active", region.IsActive)], ct);

    public Task<bool> AddSiteAsync(Site site, CancellationToken ct) =>
        Exec("""
            INSERT fleet.Site (BankId, RegionId, SiteCode, Name, City, Country, Latitude, Longitude, IsActive)
            SELECT b.BankId, r.RegionId, @code, @name, @city, @country, @lat, @lon, @active
            FROM fleet.Bank b JOIN fleet.Region r ON r.BankId = b.BankId AND r.RegionCode = @region WHERE b.BankCode = @bank
            """,
            [new("@bank", site.BankCode), new("@region", site.RegionCode), new("@code", site.Code), new("@name", site.Name), new("@city", (object?)site.City ?? DBNull.Value),
             new("@country", (object?)site.Country ?? DBNull.Value), new("@lat", (object?)site.Latitude ?? DBNull.Value), new("@lon", (object?)site.Longitude ?? DBNull.Value), new("@active", site.IsActive)], ct);

    // True when one row was inserted. A duplicate code or a missing parent inserts nothing (or violates a key), and both mean false.
    private async Task<bool> Exec(string sql, SqlParameter[] ps, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddRange(ps);
        try
        {
            return await cmd.ExecuteNonQueryAsync(ct) == 1;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            return false;
        }
    }
}
