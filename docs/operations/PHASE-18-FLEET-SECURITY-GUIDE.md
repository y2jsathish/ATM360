# Fleet management: security guide (Phase 18)

Read with `PHASE-17-SECURITY-HARDENING-GUIDE.md`. Not penetration tested; nothing has been run.

## 1. The hard boundary: no financial operations, no device access

- Phase 18 has **no path to a terminal**. Fleet projects do not reference the agent, gateway or Remote Operations (checked by boundary tests in every project). Anything done to a device uses Phase 17 Remote Operations.
- Phase 17 `ProhibitionGuard` and the command allow-list are **not changed** by Phase 18. Run their tests unchanged.
- Fleet models and scripts contain no cash, card, PIN, account, balance, transaction, dispense, cassette or payment fields. Boundary tests scan models and scripts for these words and for secret words (password, secret, private key, pfx).

## 2. Authentication and authorisation

- JWT users only. Roles: Viewer (reads), Operator, Supervisor (reports, run and read), Administrator (writes, approvals). `FleetAdministrator` is the write policy.
- **Scope is deny by default.** Every query is cut by bank, region and vendor claims. No claim, no data. An all-scope claim is needed for cross-bank actions (vendor profiles, reconciliation, all-bank schedules).
- **Dual control.** Approvals (cases, changes, releases, exceptions) need a second person; the approver is taken from the token, never the request body.
- The actor in audit and history is the authenticated name.

## 3. Data protection

- Certificates: only metadata (subject, thumbprint, dates, issuer). No private keys, no PFX, no passwords are accepted or stored.
- Configuration: stored as non-secret values; keys that look secret are rejected.
- Report output is kept in the database, never sent out. Treat `fleet.ReportRun.Content` as sensitive: it holds fleet details. Set a retention policy and restrict database access.
- CSV exports defuse formula cells.

## 4. Integrity

- Optimistic concurrency (Revision) on every mutable record. Lost updates return Conflict.
- History is append-only: scripts `DENY DELETE`, and no grant of DELETE exists (tested). Report runs also `DENY UPDATE`.
- Input checks on all text (length, characters) before it reaches the database. SQL is parameterised.

## 5. Abuse limits

- `MaxAssets`, `MaxRows`, `MaxOutputChars`, `MaxSchedulesPerBank`, page sizes. Existing API rate limiting applies.
- Schedules cannot exceed their creator's scope, so a low-privilege user cannot widen access through a schedule.

## 6. Hardening checklist

- Issue bank claims from the identity provider; review them quarterly.
- Run the API with the least-privileged database role (`atm360_api`); no DELETE.
- Keep fleet features off until needed.
- Alert on repeated 403/404 against fleet endpoints.
- Penetration test cross-bank access, scope claims, approval bypass and report scheduling.

## 7. Not verified

Everything above is by code review and tests that were written but never run. The sign-off table in `docs/checklists/07-FLEET-MANAGEMENT-PRODUCTION-CHECKLIST.md` lists what must be done before production.
