using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Atm360.XfsExplorer.Core;
using Microsoft.Data.Sqlite;

namespace Atm360.XfsExplorer.Storage;

public sealed record RetentionPolicy(int MaxAgeDays = 90, int MaxSessions = 200)
{
    public static RetentionPolicy Default { get; } = new();
}

public sealed record SessionRow(long Id, DateTimeOffset StartedUtc, DateTimeOffset? EndedUtc, string Machine, string ToolVersion, string? Notes);

public sealed record StoredStatus(long Id, DateTimeOffset TimestampUtc, string LogicalName, string DeviceClass, uint Category, bool Success, int? ResultCode,
    long ElapsedMs, string Health, string? RawHeaderJson, string? RawBufferHex, string? ParsedJson, string? Error);

/// <summary>SQLite persistence for sessions, status captures, connections, snapshots and (in later phases) events, traces and certification results.</summary>
public sealed class ExplorerStore : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    private readonly SqliteConnection _db;
    private readonly Lock _gate = new();

    public ExplorerStore(string databasePath)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = databasePath == ":memory:" ? SqliteOpenMode.Memory : SqliteOpenMode.ReadWriteCreate, ForeignKeys = true };
        _db = new SqliteConnection(builder.ToString());
        _db.Open();
        Exec("PRAGMA journal_mode=WAL;");
        Exec(Schema.Ddl);
        Exec($"INSERT INTO schema_info(version) SELECT {Schema.Version} WHERE NOT EXISTS (SELECT 1 FROM schema_info)");
    }

    public static ExplorerStore InMemory() => new(":memory:");

    public int SchemaVersion => Scalar<int>("SELECT version FROM schema_info");

    public long StartSession(string machine, string toolVersion, DateTimeOffset now, string? notes = null)
    {
        lock (_gate)
        {
            using var c = Cmd("INSERT INTO sessions(started_utc,machine,tool_version,notes) VALUES($t,$m,$v,$n); SELECT last_insert_rowid();");
            c.Parameters.AddWithValue("$t", Iso(now));
            c.Parameters.AddWithValue("$m", machine);
            c.Parameters.AddWithValue("$v", toolVersion);
            c.Parameters.AddWithValue("$n", (object?)notes ?? DBNull.Value);
            return (long)c.ExecuteScalar()!;
        }
    }

    public void EndSession(long sessionId, DateTimeOffset now)
    {
        lock (_gate)
        {
            using var c = Cmd("UPDATE sessions SET ended_utc=$t WHERE id=$id");
            c.Parameters.AddWithValue("$t", Iso(now));
            c.Parameters.AddWithValue("$id", sessionId);
            _ = c.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<SessionRow> Sessions()
    {
        lock (_gate)
        {
            using var c = Cmd("SELECT id,started_utc,ended_utc,machine,tool_version,notes FROM sessions ORDER BY id DESC");
            using var r = c.ExecuteReader();
            var list = new List<SessionRow>();
            while (r.Read())
            {
                list.Add(new SessionRow(r.GetInt64(0), Parse(r.GetString(1)), r.IsDBNull(2) ? null : Parse(r.GetString(2)), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)));
            }

            return list;
        }
    }

    public void SaveSnapshot(long sessionId, EnvironmentSnapshot snapshot) =>
        Insert("INSERT INTO env_snapshots(session_id,captured_utc,json) VALUES($s,$t,$j)", ("$s", sessionId), ("$t", Iso(snapshot.CapturedAt)), ("$j", JsonSerializer.Serialize(snapshot, Json)));

    public EnvironmentSnapshot? LatestSnapshot(long sessionId)
    {
        lock (_gate)
        {
            using var c = Cmd("SELECT json FROM env_snapshots WHERE session_id=$s ORDER BY id DESC LIMIT 1");
            c.Parameters.AddWithValue("$s", sessionId);
            return c.ExecuteScalar() is string s ? JsonSerializer.Deserialize<EnvironmentSnapshot>(s, Json) : null;
        }
    }

    public void SaveConnection(long sessionId, ConnectionInfo info) =>
        Insert("INSERT INTO connections(session_id,ts_utc,logical_name,device_class,state,service_handle,result_code,error,open_elapsed_ms) VALUES($s,$t,$n,$c,$st,$h,$rc,$e,$ms)",
            ("$s", sessionId), ("$t", Iso(info.ChangedAt)), ("$n", info.LogicalName), ("$c", info.DeviceClass.ToString()), ("$st", info.State.ToString()),
            ("$h", info.ServiceHandle), ("$rc", info.LastResultCode), ("$e", info.LastError), ("$ms", info.OpenElapsedMs));

    public long SaveStatus(long sessionId, StatusCapture c)
    {
        var header = c.Raw is null ? null : JsonSerializer.Serialize(c.Raw with { BufferHex = string.Empty }, Json);
        var gz = c.Raw is null || c.Raw.BufferHex.Length == 0 ? null : Compress(c.Raw.BufferHex);
        return Insert("INSERT INTO status_captures(session_id,ts_utc,logical_name,device_class,category,success,result_code,elapsed_ms,health,raw_header_json,raw_buffer_gz,parsed_json,error) VALUES($s,$t,$n,$cl,$cat,$ok,$rc,$ms,$h,$hd,$gz,$pj,$e)",
            ("$s", sessionId), ("$t", Iso(c.CapturedAt)), ("$n", c.LogicalName), ("$cl", c.DeviceClass.ToString()), ("$cat", (long)c.Category), ("$ok", c.Success ? 1 : 0),
            ("$rc", c.ResultCode), ("$ms", c.ElapsedMs), ("$h", c.Health.ToString()), ("$hd", header), ("$gz", gz), ("$pj", c.ParsedJson), ("$e", c.ErrorText));
    }

    public void SaveEvent(long sessionId, ExplorerEvent e) =>
        Insert("INSERT INTO events(session_id,ts_utc,service,event_class,event_id,severity,summary,data_hex_gz) VALUES($s,$t,$sv,$c,$id,$sev,$sum,$d)",
            ("$s", sessionId), ("$t", Iso(e.Timestamp)), ("$sv", e.Service), ("$c", e.EventClass.ToString()), ("$id", (long)e.EventCode), ("$sev", e.Severity.ToString()),
            ("$sum", e.EventName), ("$d", e.Data.Length == 0 ? null : Compress(e.Data)));

    public void SaveTrace(long sessionId, TraceEntry t) =>
        Insert("INSERT INTO trace_entries(session_id,ts_utc,kind,service,summary,detail_gz) VALUES($s,$t,$k,$sv,$sum,$d)",
            ("$s", sessionId), ("$t", Iso(t.Timestamp)), ("$k", t.Kind.ToString()), ("$sv", t.Service), ("$sum", t.Summary), ("$d", t.Detail is null ? null : Compress(t.Detail)));

    public void SaveCertResult(long sessionId, DateTimeOffset at, string caseId, string? deviceClass, string outcome, string? detail) =>
        Insert("INSERT INTO cert_results(session_id,ts_utc,case_id,device_class,outcome,detail) VALUES($s,$t,$c,$d,$o,$det)",
            ("$s", sessionId), ("$t", Iso(at)), ("$c", caseId), ("$d", deviceClass), ("$o", outcome), ("$det", detail));

    public IReadOnlyList<StoredStatus> Statuses(long sessionId, string? logicalName = null)
    {
        lock (_gate)
        {
            using var c = Cmd("SELECT id,ts_utc,logical_name,device_class,category,success,result_code,elapsed_ms,health,raw_header_json,raw_buffer_gz,parsed_json,error FROM status_captures WHERE session_id=$s AND ($n IS NULL OR logical_name=$n) ORDER BY id");
            c.Parameters.AddWithValue("$s", sessionId);
            c.Parameters.AddWithValue("$n", (object?)logicalName ?? DBNull.Value);
            using var r = c.ExecuteReader();
            var list = new List<StoredStatus>();
            while (r.Read())
            {
                list.Add(new StoredStatus(r.GetInt64(0), Parse(r.GetString(1)), r.GetString(2), r.GetString(3), (uint)r.GetInt64(4), r.GetInt32(5) == 1,
                    r.IsDBNull(6) ? null : r.GetInt32(6), r.GetInt64(7), r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9),
                    r.IsDBNull(10) ? null : Decompress((byte[])r.GetValue(10)), r.IsDBNull(11) ? null : r.GetString(11), r.IsDBNull(12) ? null : r.GetString(12)));
            }

            return list;
        }
    }

    public int Count(string table, long sessionId)
    {
        if (table is not ("status_captures" or "connections" or "events" or "trace_entries" or "cert_results" or "env_snapshots"))
        {
            throw new ArgumentException("Unknown table.", nameof(table));
        }

        return Scalar<int>($"SELECT COUNT(*) FROM {table} WHERE session_id={sessionId.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
    }

    /// <summary>Deletes sessions older than the age limit and the oldest sessions beyond the count limit; returns how many sessions were removed.</summary>
    public int ApplyRetention(RetentionPolicy policy, DateTimeOffset now)
    {
        lock (_gate)
        {
            var removed = 0;
            using (var c = Cmd("DELETE FROM sessions WHERE started_utc < $cut"))
            {
                c.Parameters.AddWithValue("$cut", Iso(now.AddDays(-policy.MaxAgeDays)));
                removed += c.ExecuteNonQuery();
            }

            using (var c = Cmd("DELETE FROM sessions WHERE id NOT IN (SELECT id FROM sessions ORDER BY id DESC LIMIT $n)"))
            {
                c.Parameters.AddWithValue("$n", policy.MaxSessions);
                removed += c.ExecuteNonQuery();
            }

            return removed;
        }
    }

    public void Dispose() => _db.Dispose();

    internal static byte[] Compress(string text)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(Encoding.UTF8.GetBytes(text));
        }

        return ms.ToArray();
    }

    internal static string Decompress(byte[] data)
    {
        using var gz = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var reader = new StreamReader(gz, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string s) => DateTimeOffset.Parse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);

    private SqliteCommand Cmd(string sql)
    {
        var c = _db.CreateCommand();
        c.CommandText = sql;
        return c;
    }

    private void Exec(string sql)
    {
        lock (_gate)
        {
            using var c = Cmd(sql);
            _ = c.ExecuteNonQuery();
        }
    }

    private T Scalar<T>(string sql)
    {
        lock (_gate)
        {
            using var c = Cmd(sql);
            return (T)Convert.ChangeType(c.ExecuteScalar()!, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private long Insert(string sql, params (string Name, object? Value)[] args)
    {
        lock (_gate)
        {
            using var c = Cmd(sql + "; SELECT last_insert_rowid();");
            foreach (var (n, v) in args)
            {
                c.Parameters.AddWithValue(n, v ?? DBNull.Value);
            }

            return (long)c.ExecuteScalar()!;
        }
    }
}
