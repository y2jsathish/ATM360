namespace Atm360.XfsExplorer.Storage;

/// <summary>SQLite schema. One database per ATM visit; no credentials, card data or PANs are ever stored (the tool is read-only and reads none).</summary>
public static class Schema
{
    public const int Version = 1;

    public const string Ddl = """
        CREATE TABLE IF NOT EXISTS schema_info (version INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS sessions (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            started_utc TEXT NOT NULL,
            ended_utc TEXT,
            machine TEXT NOT NULL,
            tool_version TEXT NOT NULL,
            notes TEXT);
        CREATE TABLE IF NOT EXISTS env_snapshots (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id INTEGER NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            captured_utc TEXT NOT NULL,
            json TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS connections (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id INTEGER NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            ts_utc TEXT NOT NULL,
            logical_name TEXT NOT NULL,
            device_class TEXT NOT NULL,
            state TEXT NOT NULL,
            service_handle INTEGER,
            result_code INTEGER,
            error TEXT,
            open_elapsed_ms INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS status_captures (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id INTEGER NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            ts_utc TEXT NOT NULL,
            logical_name TEXT NOT NULL,
            device_class TEXT NOT NULL,
            category INTEGER NOT NULL,
            success INTEGER NOT NULL,
            result_code INTEGER,
            elapsed_ms INTEGER NOT NULL,
            health TEXT NOT NULL,
            raw_header_json TEXT,
            raw_buffer_gz BLOB,
            parsed_json TEXT,
            error TEXT);
        CREATE TABLE IF NOT EXISTS events (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id INTEGER NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            ts_utc TEXT NOT NULL,
            service TEXT NOT NULL,
            event_class TEXT NOT NULL,
            event_id INTEGER NOT NULL,
            severity TEXT NOT NULL,
            summary TEXT NOT NULL,
            data_hex_gz BLOB);
        CREATE TABLE IF NOT EXISTS trace_entries (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id INTEGER NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            ts_utc TEXT NOT NULL,
            kind TEXT NOT NULL,
            service TEXT,
            summary TEXT NOT NULL,
            detail_gz BLOB);
        CREATE TABLE IF NOT EXISTS cert_results (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id INTEGER NOT NULL REFERENCES sessions(id) ON DELETE CASCADE,
            ts_utc TEXT NOT NULL,
            case_id TEXT NOT NULL,
            device_class TEXT,
            outcome TEXT NOT NULL,
            detail TEXT,
            evidence_json TEXT);
        CREATE INDEX IF NOT EXISTS ix_status_session ON status_captures(session_id, ts_utc);
        CREATE INDEX IF NOT EXISTS ix_events_session ON events(session_id, ts_utc);
        CREATE INDEX IF NOT EXISTS ix_trace_session ON trace_entries(session_id, ts_utc);
        CREATE INDEX IF NOT EXISTS ix_cert_session ON cert_results(session_id, case_id);
        """;
}
