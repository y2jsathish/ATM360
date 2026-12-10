using System.Data;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Atm360.Api.Contracts;
using Atm360.Server.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Services;

public sealed record EventRejection(string ReasonCode, string Details);

/// <summary>Schema and plausibility rules for one agent event. Pure, so it is tested without a database.</summary>
public sealed partial class EventValidator(IOptions<ApiOptions> options, TimeProvider time)
{
    public const int MaxAttributesLength = 2000;

    // Attribute names that suggest cardholder or key material. The agent never sends these (Phase 4); if one arrives it is a defect or an attack,
    // and the event is quarantined rather than stored. Names are split into words so "tracking" or "company" are not mistaken for "track" or "pan".
    private static readonly HashSet<string> ForbiddenWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "pan", "pin", "pinblock", "track", "track1", "track2", "track3", "cvv", "cvv2", "cvc", "secret", "password", "passwd", "key", "keyblock", "cardnumber",
    };

    private static readonly string[] ForbiddenCompact = ["cardnumber", "pinblock", "keyblock", "trackdata"];

    [GeneratedRegex("[^A-Za-z0-9]+|(?<=[a-z0-9])(?=[A-Z])")]
    private static partial Regex WordBreak();

    private static bool IsForbidden(string name)
    {
        if (WordBreak().Split(name).Any(w => w.Length > 0 && ForbiddenWords.Contains(w)))
        {
            return true;
        }

        var compact = new string(name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        return ForbiddenCompact.Any(compact.Contains);
    }

    public EventRejection? Validate(IngestEventDto e, out string? attributesJson)
    {
        attributesJson = null;
        var o = options.Value.Ingest;
        if (e.EventId == Guid.Empty)
        {
            return new("SchemaViolation", "EventId is empty.");
        }

        if (e.Sequence <= 0)
        {
            return new("SchemaViolation", "Sequence must be positive.");
        }

        if (string.IsNullOrWhiteSpace(e.EventType) || e.EventType.Length > 64 || !EventTypeText().IsMatch(e.EventType))
        {
            return new("SchemaViolation", "EventType is missing, too long or has invalid characters.");
        }

        if (e.Severity is < 1 or > 5)
        {
            return new("SchemaViolation", "Severity is out of range.");
        }

        if (e.EventClass is < 0 or > 5)
        {
            return new("SchemaViolation", "EventClass is out of range.");
        }

        if (e.DeviceState is < 0 or > 9)
        {
            return new("SchemaViolation", "DeviceState is out of range.");
        }

        if (e.CorrelationKey is { Length: > 64 })
        {
            return new("SchemaViolation", "CorrelationKey is longer than 64 characters.");
        }

        var now = time.GetUtcNow();
        if (e.OccurredUtc < now.AddDays(-o.MaxEventAgeDays) || e.OccurredUtc > now.AddMinutes(o.MaxFutureMinutes))
        {
            return new("TimeOutOfWindow", "OccurredUtc is outside the accepted window.");
        }

        if (e.Attributes is { Count: > 0 })
        {
            foreach (var k in e.Attributes.Keys)
            {
                if (IsForbidden(k))
                {
                    return new("ForbiddenField", "An attribute name is not allowed.");
                }
            }

            attributesJson = JsonSerializer.Serialize(e.Attributes);
            if (attributesJson.Length > MaxAttributesLength)
            {
                return new("SchemaViolation", "Attributes are longer than 2000 characters.");
            }
        }

        return null;
    }

    [GeneratedRegex("^[A-Za-z0-9_.\\-]+$")]
    private static partial Regex EventTypeText();
}

public sealed record IngestOutcome(bool Found, IngestEventsResult? Result);

/// <summary>
/// Stores a batch of agent events idempotently. The clustered key (OccurredUtc, AtmId, AgentSequence) is the idempotency key, so a re-sent batch
/// is absorbed as duplicates. The fast path is one transaction of multi-row INSERT statements; if any row collides it rolls back and the batch is stored row by row,
/// counting collisions as duplicates. Rejected events are quarantined by hash and metadata only, never their content.
/// </summary>
public sealed class EventIngestService(Atm360DbContext db, EventValidator validator, TimeProvider time, IDashboardNotifier notifier, StatusProjector status, ILogger<EventIngestService> logger)
{
    public async Task<IngestOutcome> IngestAsync(string terminalId, IReadOnlyList<IngestEventDto> events, CancellationToken ct)
    {
        var atm = await db.Atms.AsNoTracking().Include(a => a.Vendor).Include(a => a.Devices)
            .FirstOrDefaultAsync(a => a.TerminalId == terminalId && a.IsActive, ct);
        if (atm is null)
        {
            return new IngestOutcome(false, null);
        }

        var devices = atm.Devices.ToDictionary(d => d.LogicalName, d => d, StringComparer.OrdinalIgnoreCase);
        var now = ToMillis(time.GetUtcNow().UtcDateTime);
        var good = new List<HardwareEvent>(events.Count);
        var goodDtos = new List<(HardwareEvent Row, string? Device, string? DeviceClass)>(events.Count);
        var quarantine = new List<(IngestEventDto Dto, EventRejection Why)>();
        var seen = new HashSet<(DateTime, long)>();
        var duplicatesInBatch = 0;

        foreach (var e in events)
        {
            var why = validator.Validate(e, out var attrs);
            AtmDevice? dev = null;
            if (why is null && !string.IsNullOrWhiteSpace(e.DeviceId) && !devices.TryGetValue(e.DeviceId, out dev))
            {
                why = new EventRejection("UnknownDevice", "The device is not registered for this ATM.");
            }

            if (why is not null)
            {
                quarantine.Add((e, why));
                continue;
            }

            var occurred = ToMillis(e.OccurredUtc.UtcDateTime);
            if (!seen.Add((occurred, e.Sequence)))
            {
                duplicatesInBatch++;
                continue;
            }

            var row = new HardwareEvent
            {
                OccurredUtc = occurred,
                AtmId = atm.AtmId,
                AgentSequence = e.Sequence,
                EventId = e.EventId,
                DeviceId = dev?.DeviceId,
                VendorType = atm.Vendor.VendorType,
                EventClass = (byte)e.EventClass,
                EventType = e.EventType,
                Severity = (byte)e.Severity,
                DeviceState = (byte?)e.DeviceState,
                DeviceTimeUtc = ToMillis((e.DeviceTimeUtc ?? e.OccurredUtc).UtcDateTime),
                ReceivedUtc = now,
                Replayed = e.IsReplay,
                CorrelationKey = e.CorrelationKey,
                Attributes = attrs,
            };
            good.Add(row);
            goodDtos.Add((row, dev?.LogicalName, dev is null ? null : RefNames.DeviceClass.Name(dev.DeviceClass)));
        }

        var stored = await StoreAsync(good, ct);
        if (quarantine.Count > 0)
        {
            await QuarantineAsync(atm.AtmId, quarantine, ct);
        }

        var accepted = stored.Count;
        var duplicates = good.Count - accepted + duplicatesInBatch;
        var last = good.Count == 0 ? 0 : good.Max(g => g.AgentSequence);

        if (stored.Count > 0)
        {
            var storedKeys = stored.ToHashSet();
            await status.ProjectAsync(atm, [.. good.Where(g => storedKeys.Contains((g.OccurredUtc, g.AgentSequence)))], now, ct);
            var dtos = goodDtos.Where(g => storedKeys.Contains((g.Row.OccurredUtc, g.Row.AgentSequence)))
                .Select(g => new EventDto(g.Row.EventId, atm.TerminalId, g.Device, g.DeviceClass, RefNames.VendorType.Name(g.Row.VendorType),
                    RefNames.EventClass.Name(g.Row.EventClass), g.Row.EventType, RefNames.SeverityLevel.Name(g.Row.Severity),
                    g.Row.DeviceState is null ? null : RefNames.DeviceState.Name(g.Row.DeviceState.Value),
                    g.Row.OccurredUtc, g.Row.AgentSequence, g.Row.Replayed, g.Row.CorrelationKey, g.Row.Attributes)).ToList();
            try
            {
                await notifier.EventsAcceptedAsync(atm.TerminalId, atm.Region, atm.Vendor.VendorType, dtos, ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not push accepted events for {Terminal} to the dashboard hub. They are stored.", atm.TerminalId);
            }
        }

        return new IngestOutcome(true, new IngestEventsResult(accepted, duplicates, quarantine.Count, last));
    }

    /// <summary>
    /// The key column is datetime2(3). The bulk-copy path and the parameterised path convert sub-millisecond ticks differently (one truncates, one
    /// rounds), so the same event could get two different keys on two deliveries and escape de-duplication. Truncating here makes the key
    /// deterministic whichever path stores it.
    /// </summary>
    internal static DateTime ToMillis(DateTime utc) => new(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);

    /// <summary>Returns the keys actually stored.</summary>
    private async Task<List<(DateTime, long)>> StoreAsync(List<HardwareEvent> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var conn = (SqlConnection)db.Database.GetDbConnection();
        var wasClosed = conn.State != ConnectionState.Open;
        if (wasClosed)
        {
            await conn.OpenAsync(ct);
        }

        try
        {
            try
            {
                await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
                foreach (var chunk in rows.Chunk(RowsPerStatement))
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    var sql = new StringBuilder(Insert).Append(" VALUES ");
                    for (var i = 0; i < chunk.Length; i++)
                    {
                        sql.Append(i == 0 ? "(" : ",(");
                        sql.Append(string.Join(",", Columns.Select(c => $"@{c}{i}"))).Append(')');
                        AddParameters(cmd, chunk[i], i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }

                    cmd.CommandText = sql.ToString();
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                await tx.CommitAsync(ct);
                return rows.Select(r => (r.OccurredUtc, r.AgentSequence)).ToList();
            }
            catch (SqlException ex) when (IsDuplicate(ex))
            {
                // At least one row was already stored. The transaction was rolled back; store row by row and count the collisions.
            }

            var stored = new List<(DateTime, long)>();
            foreach (var r in rows)
            {
                try
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = Insert + " VALUES (" + string.Join(",", Columns.Select(col => "@" + col)) + ")";
                    AddParameters(cmd, r, string.Empty);
                    await cmd.ExecuteNonQueryAsync(ct);
                    stored.Add((r.OccurredUtc, r.AgentSequence));
                }
                catch (SqlException ex) when (IsDuplicate(ex))
                {
                    // already stored: idempotent success
                }
            }

            return stored;
        }
        finally
        {
            if (wasClosed)
            {
                await conn.CloseAsync();
            }
        }
    }

    private static bool IsDuplicate(SqlException ex) => ex.Errors.Cast<SqlError>().Any(e => e.Number is 2627 or 2601);

    private async Task QuarantineAsync(int atmId, List<(IngestEventDto Dto, EventRejection Why)> items, CancellationToken ct)
    {
        foreach (var (dto, why) in items)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(dto);
            var hash = SHA256.HashData(bytes);
            var details = why.Details.Length <= 500 ? why.Details : why.Details[..500];
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT evt.QuarantinedEvents (AtmId, EventId, ReasonCode, Details, PayloadHash, PayloadLength) VALUES ({atmId}, {(dto.EventId == Guid.Empty ? null : dto.EventId)}, {why.ReasonCode}, {details}, {hash}, {bytes.Length})", ct);
        }
    }

    private static readonly string[] Columns =
        ["OccurredUtc", "AtmId", "AgentSequence", "EventId", "DeviceId", "VendorType", "EventClass", "EventType", "Severity", "DeviceState", "DeviceTimeUtc", "ReceivedUtc", "Replayed", "CorrelationKey", "Attributes"];

    private static readonly string Insert = "INSERT evt.HardwareEvents (" + string.Join(", ", Columns) + ")";

    // 15 parameters per row; SQL Server allows 2100 per command.
    private const int RowsPerStatement = 100;

    private static void AddParameters(SqlCommand cmd, HardwareEvent r, string suffix)
    {
        void P(string name, SqlDbType type, object? value, int size = 0)
        {
            var p = size > 0 ? cmd.Parameters.Add("@" + name + suffix, type, size) : cmd.Parameters.Add("@" + name + suffix, type);
            p.Value = value ?? DBNull.Value;
        }

        P("OccurredUtc", SqlDbType.DateTime2, r.OccurredUtc);
        P("AtmId", SqlDbType.Int, r.AtmId);
        P("AgentSequence", SqlDbType.BigInt, r.AgentSequence);
        P("EventId", SqlDbType.UniqueIdentifier, r.EventId);
        P("DeviceId", SqlDbType.Int, r.DeviceId);
        P("VendorType", SqlDbType.TinyInt, r.VendorType);
        P("EventClass", SqlDbType.TinyInt, r.EventClass);
        P("EventType", SqlDbType.VarChar, r.EventType, 64);
        P("Severity", SqlDbType.TinyInt, r.Severity);
        P("DeviceState", SqlDbType.TinyInt, r.DeviceState);
        P("DeviceTimeUtc", SqlDbType.DateTime2, r.DeviceTimeUtc);
        P("ReceivedUtc", SqlDbType.DateTime2, r.ReceivedUtc);
        P("Replayed", SqlDbType.Bit, r.Replayed);
        P("CorrelationKey", SqlDbType.VarChar, r.CorrelationKey, 64);
        P("Attributes", SqlDbType.NVarChar, r.Attributes, 2000);
    }
}
