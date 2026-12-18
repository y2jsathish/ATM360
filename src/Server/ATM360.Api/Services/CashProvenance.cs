using Atm360.Server.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Atm360.Api.Services;

/// <summary>
/// Cash-data provenance (G-08). The value is stored with the data at ingest (db/34_CashProvenance.sql) and is never inferred from timestamps.
/// Live is the agent's statement that it read hardware; the server cannot prove it. Test is accepted only from terminals the server is configured to trust for it.
/// </summary>
public static class CashProvenance
{
    public const byte Unknown = 0, Live = 1, Replay = 2, Test = 3;

    public const string SchemaMessage = "Cash provenance needs db/34_CashProvenance.sql, which has not been applied to this database.";

    public static string Name(byte source) => source switch { Live => "Live", Replay => "Replay", Test => "Test", _ => "Unknown" };

    /// <summary>Missing or blank means Unknown. Anything but Live, Replay or Test (any case) is refused. Test needs the terminal to be on the configured list.</summary>
    public static bool TryParse(string? text, string terminalId, IEnumerable<string> testTerminals, out byte source, out string? error)
    {
        source = Unknown;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        switch (text.Trim().ToLowerInvariant())
        {
            case "live":
                source = Live;
                return true;
            case "replay":
                source = Replay;
                return true;
            case "test":
                if (!testTerminals.Contains(terminalId, StringComparer.OrdinalIgnoreCase))
                {
                    error = "Source Test is not accepted from this terminal.";
                    return false;
                }

                source = Test;
                return true;
            default:
                error = "Source must be Live, Replay or Test.";
                return false;
        }
    }

    /// <summary>The database is missing the Source column or the procedure parameter (207), a procedure was called with too many arguments (8144) or a permission is missing.</summary>
    public static bool IsSchemaMissing(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is SqlException { Number: 207 or 8144 or 229 or 230 or 262 })
            {
                return true;
            }
        }

        return false;
    }

    public sealed record SourceRow(int Id, DateTime? At, byte Source);

    public sealed record HistorySourceRow(int Id, DateTime At, byte Source, int AtmId);

    /// <summary>Source per row, read separately so the main cash queries keep working on a database that does not have the column. Empty (not an error) when it is missing.</summary>
    public static async Task<Dictionary<int, byte>> CassetteSourcesAsync(Atm360DbContext db, IReadOnlyCollection<int> cassetteIds, ILogger? log, CancellationToken ct)
    {
        if (cassetteIds.Count == 0)
        {
            return [];
        }

        try
        {
            var rows = await db.Database.SqlQuery<SourceRow>($"SELECT CassetteId AS Id, CAST(NULL AS DATETIME2(3)) AS At, Source FROM core.CashCassette")
                .Where(r => cassetteIds.Contains(r.Id)).ToListAsync(ct);
            return rows.ToDictionary(r => r.Id, r => r.Source);
        }
        catch (Exception ex) when (IsSchemaMissing(ex))
        {
            log?.LogDebug("Cash provenance is not available: db/34_CashProvenance.sql has not been applied.");
            return [];
        }
    }

    /// <summary>Source of each history point of one ATM in a window, keyed by cassette and observation time.</summary>
    public static async Task<Dictionary<(int Cassette, DateTime At), byte>> HistorySourcesAsync(Atm360DbContext db, int atmId, DateTime start, DateTime end, ILogger? log, CancellationToken ct)
    {
        try
        {
            var rows = await db.Database.SqlQuery<HistorySourceRow>($"SELECT CassetteId AS Id, ObservedUtc AS At, Source, AtmId FROM core.CashLevelHistory")
                .Where(r => r.AtmId == atmId && r.At >= start && r.At < end).ToListAsync(ct);
            return rows.ToDictionary(r => (r.Id, r.At), r => r.Source);
        }
        catch (Exception ex) when (IsSchemaMissing(ex))
        {
            log?.LogDebug("Cash provenance is not available: db/34_CashProvenance.sql has not been applied.");
            return [];
        }
    }
}
