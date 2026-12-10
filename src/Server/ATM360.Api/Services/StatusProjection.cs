using System.Data;
using System.Text.Json;
using Atm360.Api.Contracts;
using Atm360.Server.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Atm360.Api.Services;

/// <summary>The agent's conclusion for the whole ATM, read from an AtmStateChanged event.</summary>
public sealed record AtmStateReport(byte State, string Reason, DateTime ObservedUtc);

/// <summary>What is known about one device after folding events: its state, the conditions currently raised, and the time of the last relevant event.</summary>
public sealed record DeviceFold(byte? State, IReadOnlyCollection<string> Conditions, DateTime? ObservedUtc);

/// <summary>The columns written to core.DeviceStatus.</summary>
public sealed record DeviceStatusValues(byte? State, byte Alarm, byte? PaperState, bool? TamperActive, bool? AnyDoorOpen, bool? SafeOpen, string DetailJson, DateTime ObservedUtc);

/// <summary>
/// Pure rules that turn stored agent events into the latest ATM and device status (Phase 2, 6.1). No database, so every rule is tested directly.
/// An event older than what is already held never overwrites it, and an unknown value is never turned into a default "OK".
/// </summary>
public static class StatusRules
{
    public const string AtmStateChanged = "AtmStateChanged";
    public const string ConditionRaised = "ConditionRaised";
    public const string ConditionCleared = "ConditionCleared";
    public const byte AgentClass = 5;

    private const byte SiuClass = 6;
    private const byte PrinterClass = 4;
    private const byte CashDispenserClass = 2;
    private const byte CashRecyclerClass = 3;

    private static readonly IReadOnlyDictionary<string, byte> OperationalByName = RefNames.OperationalState.ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.OrdinalIgnoreCase);

    /// <summary>The latest AtmStateChanged in the batch, or null. Ties on time go to the higher agent sequence.</summary>
    public static AtmStateReport? LatestAtmState(IEnumerable<HardwareEvent> events)
    {
        var e = events.Where(x => x.EventClass == AgentClass && x.EventType == AtmStateChanged).OrderBy(x => x.OccurredUtc).ThenBy(x => x.AgentSequence).LastOrDefault();
        if (e is null)
        {
            return null;
        }

        var a = ReadAttributes(e.Attributes);
        if (!a.TryGetValue("current", out var name) || !OperationalByName.TryGetValue(name, out var state))
        {
            return null;
        }

        var reason = a.TryGetValue("reason", out var code) ? code : string.Empty;
        if (a.TryGetValue("detail", out var detail) && detail.Length > 0)
        {
            reason = reason.Length > 0 ? $"{reason}: {detail}" : detail;
        }

        if (a.TryGetValue("stale", out var stale) && string.Equals(stale, "true", StringComparison.OrdinalIgnoreCase))
        {
            reason = reason.Length > 0 ? $"{reason} [stale]" : "[stale]";
        }

        return new AtmStateReport(state, reason.Length > 200 ? reason[..200] : reason, e.OccurredUtc);
    }

    /// <summary>
    /// Applies a device's events in time order to what is held. Events at or before <paramref name="current"/>'s time are skipped, so a replay
    /// after an outage cannot undo newer information. Returns null when nothing in the batch is newer.
    /// </summary>
    public static DeviceFold? Fold(DeviceFold current, IEnumerable<HardwareEvent> deviceEvents)
    {
        var conditions = new SortedSet<string>(current.Conditions, StringComparer.Ordinal);
        var state = current.State;
        var observed = current.ObservedUtc;
        var changed = false;
        foreach (var e in deviceEvents.OrderBy(x => x.OccurredUtc).ThenBy(x => x.AgentSequence))
        {
            if (current.ObservedUtc is { } held && e.OccurredUtc <= held)
            {
                continue;
            }

            var relevant = false;
            if (e.EventType is ConditionRaised or ConditionCleared)
            {
                if (ReadAttributes(e.Attributes).TryGetValue("condition", out var c) && c.Length is > 0 and <= 40 && !string.Equals(c, "Online", StringComparison.Ordinal))
                {
                    relevant = true;
                    if (e.EventType == ConditionRaised)
                    {
                        conditions.Add(c);
                    }
                    else
                    {
                        conditions.Remove(c);
                    }
                }
            }

            if (e.DeviceState is { } s)
            {
                state = s;
                relevant = true;
            }

            if (relevant)
            {
                observed = e.OccurredUtc;
                changed = true;
            }
        }

        return changed ? new DeviceFold(state, conditions, observed) : null;
    }

    /// <summary>The columns for a device of the given class. Class specific flags stay null for classes they do not apply to.</summary>
    public static DeviceStatusValues ToValues(byte deviceClass, DeviceFold fold)
    {
        var has = (string c) => fold.Conditions.Contains(c);
        var alarm = fold.Conditions.Count > 0 ? (byte)2 : (byte)1;
        byte? paper = null;
        if (deviceClass == PrinterClass)
        {
            paper = has("PaperOut") ? (byte)3 : has("PaperLow") ? (byte)2 : fold.State is 1 or 7 ? (byte)1 : (byte)0;
        }

        var siu = deviceClass == SiuClass;
        bool? safe = siu || deviceClass is CashDispenserClass or CashRecyclerClass ? has("SafeOpen") : null;
        var json = JsonSerializer.Serialize(new { conditions = fold.Conditions });
        return new DeviceStatusValues(fold.State, alarm, paper, siu ? has("Tamper") : null, siu ? has("DoorOpen") || has("SafeOpen") : null, safe, json, fold.ObservedUtc!.Value);
    }

    public static IReadOnlyCollection<string> ConditionsFromDetail(string? detailJson)
    {
        if (string.IsNullOrWhiteSpace(detailJson))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(detailJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("conditions", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                return [.. arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)];
            }
        }
        catch (JsonException)
        {
        }

        return [];
    }

    private static Dictionary<string, string> ReadAttributes(string? json)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json))
        {
            return d;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.String)
                    {
                        d[p.Name] = p.Value.GetString() ?? string.Empty;
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return d;
    }
}

/// <summary>
/// Writes the status derived from a batch of stored events. It runs after the events are stored and never fails the ingest: if it cannot write,
/// it logs and the next batch or the next state change repairs it, because only the latest state is kept.
/// </summary>
public sealed class StatusProjector(Atm360DbContext db, ILogger<StatusProjector> log)
{
    public async Task ProjectAsync(Atm atm, IReadOnlyList<HardwareEvent> stored, DateTime receivedUtc, CancellationToken ct)
    {
        if (stored.Count == 0)
        {
            return;
        }

        try
        {
            var conn = (SqlConnection)db.Database.GetDbConnection();
            var wasClosed = conn.State != ConnectionState.Open;
            if (wasClosed)
            {
                await conn.OpenAsync(ct);
            }

            try
            {
                await ProjectDevicesAsync(conn, atm, stored, receivedUtc, ct);
                if (StatusRules.LatestAtmState(stored) is { } report)
                {
                    await using var cmd = new SqlCommand("core.usp_ApplyAtmReportedState", conn) { CommandType = CommandType.StoredProcedure };
                    cmd.Parameters.AddWithValue("@AtmId", atm.AtmId);
                    cmd.Parameters.Add(new SqlParameter("@State", SqlDbType.TinyInt) { Value = report.State });
                    cmd.Parameters.Add(new SqlParameter("@Reason", SqlDbType.NVarChar, 200) { Value = report.Reason });
                    cmd.Parameters.Add(new SqlParameter("@ObservedUtc", SqlDbType.DateTime2) { Value = report.ObservedUtc });
                    await cmd.ExecuteNonQueryAsync(ct);
                }
            }
            finally
            {
                if (wasClosed)
                {
                    await conn.CloseAsync();
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Could not update the derived status of {Terminal}. The events are stored; the status is corrected by the next change.", atm.TerminalId);
        }
    }

    private static async Task ProjectDevicesAsync(SqlConnection conn, Atm atm, IReadOnlyList<HardwareEvent> stored, DateTime receivedUtc, CancellationToken ct)
    {
        var byDevice = stored.Where(e => e.DeviceId is not null).GroupBy(e => e.DeviceId!.Value).ToList();
        if (byDevice.Count == 0)
        {
            return;
        }

        var held = new Dictionary<int, DeviceFold>();
        await using (var read = new SqlCommand($"SELECT DeviceId, State, ObservedUtc, DetailJson FROM core.DeviceStatus WHERE DeviceId IN ({string.Join(',', byDevice.Select(g => g.Key))})", conn))   // integers only
        await using (var r = await read.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                held[r.GetInt32(0)] = new DeviceFold(r.GetByte(1) == 0 ? null : r.GetByte(1), StatusRules.ConditionsFromDetail(r.IsDBNull(3) ? null : r.GetString(3)), DateTime.SpecifyKind(r.GetDateTime(2), DateTimeKind.Utc));
            }
        }

        foreach (var g in byDevice)
        {
            var device = atm.Devices.FirstOrDefault(d => d.DeviceId == g.Key);
            if (device is null)
            {
                continue;
            }

            var current = held.TryGetValue(g.Key, out var h) ? h : new DeviceFold(null, [], null);
            if (StatusRules.Fold(current, g) is not { } fold)
            {
                continue;
            }

            var v = StatusRules.ToValues(device.DeviceClass, fold);
            await using var cmd = new SqlCommand("core.usp_ApplyDeviceStatus", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@DeviceId", g.Key);
            cmd.Parameters.Add(new SqlParameter("@State", SqlDbType.TinyInt) { Value = v.State is null ? DBNull.Value : v.State });
            cmd.Parameters.Add(new SqlParameter("@Alarm", SqlDbType.TinyInt) { Value = v.Alarm });
            cmd.Parameters.Add(new SqlParameter("@PaperState", SqlDbType.TinyInt) { Value = v.PaperState is null ? DBNull.Value : v.PaperState });
            cmd.Parameters.Add(new SqlParameter("@TamperActive", SqlDbType.Bit) { Value = v.TamperActive is null ? DBNull.Value : v.TamperActive });
            cmd.Parameters.Add(new SqlParameter("@AnyDoorOpen", SqlDbType.Bit) { Value = v.AnyDoorOpen is null ? DBNull.Value : v.AnyDoorOpen });
            cmd.Parameters.Add(new SqlParameter("@SafeOpen", SqlDbType.Bit) { Value = v.SafeOpen is null ? DBNull.Value : v.SafeOpen });
            cmd.Parameters.Add(new SqlParameter("@DetailJson", SqlDbType.NVarChar, 2000) { Value = v.DetailJson });
            cmd.Parameters.Add(new SqlParameter("@ObservedUtc", SqlDbType.DateTime2) { Value = v.ObservedUtc });
            cmd.Parameters.Add(new SqlParameter("@ReceivedUtc", SqlDbType.DateTime2) { Value = receivedUtc });
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}
