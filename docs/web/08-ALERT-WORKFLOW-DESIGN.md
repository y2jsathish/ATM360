# G-05 alert assignment and workflow: design for approval

**Status: not implemented. This needs a database schema change and alert-engine review, so work on it is stopped until you approve.**

## Goals
Assignment and ownership, investigation comments, resolution notes, aging, escalation tracking, audit history. Existing transitions, ETags and concurrency control stay as they are.

## What exists today
`alr.Alerts` (state, severity, acknowledged by/at, resolution reason, `RowVer` ETag), `alr.AlertHistory` (every transition with actor and notes), `AlertService` with `If-Match` handling, roles Operator (acknowledge, resolve), Supervisor (suppress).

## Proposed schema (additive; nothing existing changes shape)
```sql
ALTER TABLE alr.Alerts ADD AssignedTo NVARCHAR(256) NULL, AssignedUtc DATETIME2(3) NULL;   -- nullable, no default needed
CREATE TABLE alr.AlertComments (
  CommentId BIGINT IDENTITY PRIMARY KEY, AlertId BIGINT NOT NULL REFERENCES alr.Alerts(AlertId),
  CreatedUtc DATETIME2(3) NOT NULL DEFAULT SYSUTCDATETIME(), Author NVARCHAR(256) NOT NULL,
  Kind VARCHAR(16) NOT NULL,            -- Comment | ResolutionNote
  Body NVARCHAR(2000) NOT NULL);
CREATE INDEX IX_AlertComments_Alert ON alr.AlertComments(AlertId, CreatedUtc);
-- aging is computed (now - FirstSeenUtc), not stored; escalation already appears as AlertHistory action 'Escalated'.
```
Assignment changes and comments also write an `AlertHistory` row (new actions `Assigned`, `Unassigned`, `Commented`) so the audit trail stays in one place and `aud.AuditLog` remains the tamper-evident record.

## API (all additive)
- `PUT /alerts/{id}/assignee` body `{assignee|null}`, Operator, requires `If-Match`; assigning to someone else is Supervisor.
- `POST /alerts/{id}/comments` body `{kind, body}`, Operator; `GET /alerts/{id}/comments`, Viewer.
- `AlertDto` gains `assignedTo`, `assignedUtc`, `ageMinutes` (optional trailing members).

## Impact
- **Alert lifecycle:** none. Assignment and comments do not change `State`. `RowVer` changes on assignment, so a stale client gets 412 exactly like today.
- **Alert engine:** the engine must not overwrite `AssignedTo` when it merges an occurrence into an open alert (it already updates only count, last seen, severity). One regression test to add. Reopen keeps the assignee; auto-resolve keeps it for the record.
- **Authorization:** existing role ranks; assignee names are free text from the token's user name claim, validated for length and control characters. Comments are plain text, rendered encoded, never HTML.
- **Privacy:** comments can contain personal data; retention should follow the alert history (add to the existing retention job on approval).
- **Audit:** every write appends to `AlertHistory` and `aud.AuditLog` through the existing procedure.
- **Migration:** one idempotent script `db/08_AlertWorkflow.sql` (guarded `IF COL_LENGTH(...) IS NULL`), applied first to a copy of the lab database.
- **Rollback:** `DROP TABLE alr.AlertComments; ALTER TABLE alr.Alerts DROP COLUMN AssignedTo, AssignedUtc;` is safe because nothing else depends on them; the API change is optional properties, so an older portal keeps working.
- **Test plan:** unit (validation, rank rules), SQL integration (ETag conflict, engine merge keeps assignee, scope isolation, history rows), portal component tests (assign, comment, stale ETag), a WPF contract regression (the WPF client ignores unknown properties).

## Decision needed
Approve the schema and API above, or amend them. Until then the portal keeps showing the existing alert fields only.
