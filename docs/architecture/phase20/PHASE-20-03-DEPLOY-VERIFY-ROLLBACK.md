# Phase 20: install, verification and rollback (DEV lab)

Scope: the controlled DEV lab (server DESKTOP-8FPJU0L, ATM DN200V-LAB01, AgentSite 5001, UserSite 5002, Web 5003). Nothing here is for production. Every Phase 20 feature is off until switched on in configuration.

Status of this guide: written from the code, not from a lab run. No step below has been executed on Windows, on SQL Server or on a Diebold Nixdorf ATM.

## 1. What can be switched on

| Capability | State in code | Switch | Needs before use |
|---|---|---|---|
| Allow-listed diagnostics (`diag.hostname`, `diag.ipconfig`, `diag.systeminfo`, `diag.sc.query`, `diag.wmi`, `diag.processes`) | Built and unit-tested | `RemoteOperations:Enabled` and the type in `RemoteOperations:EnabledCommandTypes` | Run once on the lab ATM (Windows executables never ran in CI) |
| Remote Operations and Operation History pages | Built | Appear with `RemoteOperations:Enabled` | None |
| `file.pull` and `file.push` | Built, unit-tested | Server: `FileTransfer:Enabled`, `FileTransfer:StorePath`, and for push `FileTransfer:OutboundPath`. ATM: `RemoteOperations:Agent:FileTransfer` roots, with `AllowWrite` on a root for push. Add the types to `RemoteOperations:EnabledCommandTypes` | Run on the lab ATM with a test file; apply script 32 |
| EJ collection (agent) | Built | `RemoteOperations:Agent:Ej:Enabled` | Vendor folder, pattern and record marker; compliance review |
| EJ ingest (server) | Built | `Ej:Enabled` (needs `RemoteOperations:Enabled`) | `Ej:StorePath`, DPAPI key file, script 35 |
| EJ collection status page | Built | Appears with `Ej:Enabled` | Supervisor role |
| Hardware reset | Framework and simulation only | Not in the catalogue | Specialist approval and lab test |
| Reboot | State machine only | Not in the catalogue | Lab procedure approval, wiring |
| Service restart | Phase 17 behaviour plus window and dependent checks | Existing service map; optional `Services:MaintenanceWindows` | Windows dependent lookup unverified |

## 2. Install order

1. Back up the ATM360 database.
2. Apply `db/32_RemoteOps_EJ.sql`, then `db/35_EjBatch.sql`, with `sqlcmd -S <server> -b -I -v DatabaseName=ATM360 -i <file>`. Both are additive and re-runnable. Apply them to a copy first: neither has run on a SQL Server yet.
3. Deploy the API and Web builds from the merged `main`. Existing behaviour is unchanged while the switches are off.
4. Server settings (example, DEV only):
   - `RemoteOperations:Enabled = true`, `RemoteOperations:EnabledCommandTypes = [ "diag.hostname" ]` to start with one type.
   - For EJ: `Ej:Enabled = true`, `Ej:StorePath = D:\ATM360\ej` (absolute, outside any web root, the API service account has write access, nobody else does), `Ej:KeyId = ej-1`.
5. The first EJ start creates `keys\ej-1.ejkey`, wrapped with Windows DPAPI for this machine. Back it up with the database: a restored database without this key file cannot decrypt old journals. A key that cannot be unwrapped is reported absent and is never silently replaced.
6. Agent settings on DN200V-LAB01 (see `deploy/remote-operations/appsettings.Agent.RemoteOperations.example.json`): set `RemoteOperations:Agent:StateDirectory`; for EJ set `Ej:Enabled`, one root with an absolute local folder and a file pattern, and `MaskPan = true`.
7. Restart the API and the agent.

## 3. Verification

Do these in order and stop at the first failure.

1. `GET /api/v1/operations/catalogue` returns the types with a `riskClass`; only the types you enabled show `enabled: true`.
2. Request `diag.hostname` for DN200V-LAB01 from the Remote Operations page. Expect the command to reach Completed and an evidence bundle to appear. Check the audit chain: `GET /api/v1/operations/audit/verify` reports valid.
3. Self-approval: the requester must not be able to approve their own request that needs approval (the button is hidden and the server refuses).
4. EJ, with a test journal containing no real customer data: append lines to the file in the approved folder. Within one interval expect a batch on the server, a row in `ej.Batch`, and the `/ej` page showing the source. Repeat after restarting the API: a resent batch must be answered Duplicate, not stored twice.
5. Confirm masking: a test line with a 16-digit test number must be stored with only the last four digits.
6. Confirm the source journal file is unchanged and still present.
7. Confirm logs: search the API and agent logs for the test line text. It must not appear.

## 4. Rollback

1. Switch the features off: `Ej:Enabled = false`, remove entries from `RemoteOperations:EnabledCommandTypes`, `RemoteOperations:Agent:Ej:Enabled = false`. Restart. This alone returns behaviour to before Phase 20.
2. Redeploy the previous API, Web and agent builds if needed.
3. Database, only if you must remove the tables: export first, then run `db/Rollback_35_EjBatch.sql` and `db/Rollback_32_RemoteOps_EJ.sql` (each refuses to drop a table that holds rows unless `@Force = 1` is set in the script). Existing Phase 17 tables are untouched by both.
4. Encrypted blobs under `Ej:StorePath` are not removed by any script. Keep or destroy them according to the retention decision, together with the key file.

## 5. Not done in this phase

See `PHASE-20-04-KNOWN-LIMITATIONS-AND-COMPLETION.md`.
