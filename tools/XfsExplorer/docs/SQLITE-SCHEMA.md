# SQLite schema (version 1)

One database file, `explorer.db`, written in WAL mode. Raw payload bytes and trace details are gzip-compressed.

| Table | Purpose | Key columns |
|---|---|---|
| `schema_info` | schema version | `version` |
| `sessions` | one row per visit | `id`, `started_utc`, `ended_utc`, `machine`, `tool_version` |
| `env_snapshots` | environment captures (JSON) | `session_id`, `captured_utc`, `json` |
| `connections` | every state change of a logical service | `logical_name`, `state`, `service_handle`, `result_code`, `error`, `open_elapsed_ms` |
| `status_captures` | every WFSGetInfo read | `logical_name`, `device_class`, `category`, `success`, `result_code`, `health`, `raw_header_json`, `raw_buffer_gz`, `parsed_json` |
| `events` | XFS events | `service`, `event_class`, `event_id`, `severity`, `summary`, `data_hex_gz` |
| `trace_entries` | the trace | `kind`, `service`, `summary`, `detail_gz` |
| `cert_results` | certification observations | `case_id`, `outcome`, `detail`, `evidence_json` |

All child tables reference `sessions(id)` with `ON DELETE CASCADE`; retention deletes whole sessions (older than the age limit, or beyond the count limit).

Timestamps are UTC ISO-8601 (`O` format). Nothing here holds credentials, card data or PINs.

## Useful queries
```sql
-- latest status per service in a session
SELECT logical_name, health, ts_utc FROM status_captures WHERE session_id = 1 ORDER BY id DESC;
-- every failed read
SELECT logical_name, result_code, error FROM status_captures WHERE success = 0;
-- how long each service took to open
SELECT logical_name, state, open_elapsed_ms FROM connections ORDER BY id;
```
The application writes every table during a visit: sessions, environment snapshots, connection changes, status captures, events, trace entries and certification observations.
