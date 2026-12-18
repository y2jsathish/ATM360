# G-05 alert assignment and workflow: design for approval

**Status: approved and implemented in 0.3.0-dev. The database script is written but NOT applied to any database. See "As built" at the end for what differs from the proposal.**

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

## As built (0.3.0-dev)
Done as proposed, with these deliberate differences:
1. **No foreign key from `alr.AlertComments` to `alr.Alerts`.** The existing retention job deletes archived alerts; a foreign key would make that job fail. Comments of archived alerts therefore stay until a retention step for them is approved (not built).
2. **The alert entity does not map the new columns.** Assignment is read and written with explicit SQL in new code only. Result: on a database where `33_AlertWorkflow.sql` has not run, the existing alert list, detail and commands keep working unchanged (assignee just shows as empty), and only the new assignment and comment routes answer 503 with a message naming the script. Apply the script before relying on the feature.
3. Assignment is a conditional `UPDATE ... WHERE RowVer = @etag`, so a stale `If-Match` gives 412 and a lost race gives 409. Assigning is refused on resolved alerts (409).
4. `PUT /alerts/{id}/assignee` accepts the literal `@me` so a client does not have to know which claim the API takes the user name from.
5. History rows for comments say "Comment added", not the text: comments can hold personal data and the history is kept for years. Audit details hold kind and length only.
6. Not built: escalation tracking beyond the existing `Escalated` history action, comment retention, editing or deleting comments (comments are append-only on purpose).

Apply order: (1) apply `db/33_AlertWorkflow.sql` to a copy of the lab database, check it, then the lab database; (2) update the API; (3) update the portal. Rollback: `db/Rollback_33_AlertWorkflow.sql` (refuses while comments exist unless forced) and the previous API release.
**Not executed against SQL Server:** the SQL script and the 4 endpoint tests were written but never run in this project's environment.
