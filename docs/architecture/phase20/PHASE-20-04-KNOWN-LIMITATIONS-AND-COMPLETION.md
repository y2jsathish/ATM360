# Phase 20: known limitations and completion report

Written from the repository state at the time of writing. Nothing here claims real-hardware validation.

## 1. Completion by phase

| Phase | Result |
|---|---|
| 1 Assessment | Done: `PHASE-20-01`, `PHASE-20-02` |
| 2 Security framework | Done: risk class (derived, four values), narrow device-reset exemption, path policy, replay store, no-self-approval trigger in the schema script |
| 3 Diagnostics | Code and unit tests done. Windows executables not run |
| 4 File transfer | `file.pull` (ATM to server) and `file.push` (server library to ATM, Critical, two approvals, no overwrite, no executables, hash pinned at approval). HTTPS endpoints, `ops.FileTransfer` history and `GET /api/v1/operations/transfers` done. History page, abandoned-transfer sweeper, push-library upload and received-file download done (Supervisor, audited) |
| 5 EJ collection | Agent service and core done and tested. No real vendor journal |
| 6 EJ streaming | Ingest endpoint, encrypted store, SQL batch index done. Not run on SQL Server |
| 7 Service restart | Maintenance windows and running-dependent refusal added on the ATM. Windows dependent lookup not run on Windows |
| 8 Hardware reset | Preconditions and simulation done. `device.reset` is in the catalogue as SIMULATION ONLY (High risk, class IDC, CDM, CIM, PTR or SIU, off until enabled on the server and `RemoteOperations:Agent:DeviceReset:Enabled` on the ATM). There is no real adapter and no real mode |
| 9 Reboot | State machine and boot-id evidence done. `os.reboot` is in the catalogue as SIMULATION ONLY (Critical, two approvals from the dispatcher, no parameters, off until enabled on the server and `RemoteOperations:Agent:RebootSimulation:Enabled` on the ATM). The agent runs the real preflight and a persisted one-per-24-hours loop guard, then reports what it would have done. It never calls shutdown. The server-side `RebootWorkflow` (states, return and verify timeouts, administrator unblock) is still not driven by real events, and there is no real restart |
| 10 Web portal | Remote Operations, Operation History, approval queue filter, EJ collection status. EJ content download done (API and a download panel on `/ej`, shown only to Supervisors who also hold `EjReader`). EJ search, explorer, configuration and retention pages not built |
| 11 Security and performance testing | Unit-level and HTTP-level security tests exist (roles, scope, reason, audit failure, tampered content, traversal names). No penetration test, no load test |
| 12 Controlled DEV deployment | Guide written (`PHASE-20-03`), lab test pack and helper exe written (`lab-pack/`). Not executed |

## 2. Never verified

- Windows executables behind `diag.ipconfig`, `diag.systeminfo`, `diag.sc.query` and the PowerShell behind `diag.wmi`.
- `db/32_RemoteOps_EJ.sql` and `db/35_EjBatch.sql`, and every SQL class that uses them, on a real SQL Server.
- DPAPI key custody on Windows.
- Boot-id evidence with fast startup or hibernation on a real ATM.
- Symlink and reparse-point tests (they return early on Windows).
- Anything against Diebold Nixdorf, NCR, Hyosung, GRG or OKI hardware. No vendor EJ profile exists.
- The portal pages in a browser.

## 3. Known limitations

- File transfer: a read-only history page exists (`/remote-ops/transfers`), and a Supervisor can add files to the `file.push` library (no overwrite, no executables, size limit, audit `LibraryFileUploaded`) and download completed `file.pull` files in scope (audit `TransferDownloaded`). Both have HTTP-level tests, but neither has been tried in a real browser, with large files or against a real server, only the library class and the page. Abandoned transfers are marked Failed after `FileTransfer:AbandonedAfterMinutes` (default 90).
- EJ content download: `POST /api/v1/ej/download` returns stored journal for one terminal and source over a range of batch sequences (at most 5000 batches and `Ej:MaxDownloadMegabytes`, default 20). It needs the Supervisor role and the separate `EjReader` role (Administrator does not include it), a terminal in the caller's scope, and a reason of 5 to 150 characters. The access is written to the `ej.AccessAudit` hash chain (key from `Ej:AccessAuditKeyFile`, 32+ bytes, required outside Development) before any content is decrypted; if it cannot be written, nothing is released. Every batch is checked against its ingest SHA-256 and one bad batch fails the whole read. The reason, actor, ATM and file range are recorded, never journal text. `ej.AccessAudit` is written through `ej.usp_AppendAccessAudit`; that SQL, and the head read, have not been run on SQL Server. `GET /api/v1/ej/access-audit/verify` (Supervisor) recomputes the chain and returns ok, the row count and the first bad sequence, never a row. Not built: search, a file explorer, configuration and retention pages, and an endpoint that verifies the access chain.
- EJ retention, legal hold and purge are schema only. Nothing deletes anything.
- Masking is a pattern-based PAN mask. It does not recognise other personal data in journals. A compliance review must decide before real customer data.
- One key id is active at a time. Rotation is possible (old keys stay readable by id) but there is no rotation tool.
- The EJ ingest serialises batches per API node; throughput under many ATMs was not measured.
- Backpressure exists in the ingest (`SlowDown`) but nothing sets it from storage or database load yet.
- `os.reboot` only simulates (see phase 9): its facts come from configuration, unset facts are unknown and unknown refuses, and a result can never prove a restart because no restart happens. `file.pull`, `file.push`, `device.reset` and `os.reboot` are in the catalogue and are off until named in `RemoteOperations:EnabledCommandTypes`. `device.reset` only simulates: the agent has no way to read real device state, so device facts come from configuration (`RemoteOperations:Agent:DeviceReset`), every unset fact is unknown, and unknown refuses. A real reset needs the specialist-approved procedure, a real adapter and a source of real device state, and is not built.

## 4. Decisions still needed from you

1. Compliance approval and a retention period for real EJ data.
2. Diebold Nixdorf specialist: journal folder, file pattern, record marker and reset procedure for DN200V.
3. Decided for the DEV lab: Supervisor plus the separate `EjReader` grant, reason of 5 to 150 characters. Compliance still has to confirm this before real customer data.
4. Production key custody (the DEV choice is machine DPAPI).
5. Approval of a lab test plan for reset and reboot before any wiring.

## 5. Suggested next work, in order

1. Run the lab test pack in `lab-pack/PHASE-20-05-LAB-TEST-PACK.md` (it supersedes the verification section of `PHASE-20-03`) and record the results.
2. A portal page for the EJ access-chain check (`GET /api/v1/ej/access-audit/verify` exists).
3. A real reboot or reset, after decision 5: a specialist-approved procedure, a real adapter, a source of real device state, and driving `RebootWorkflow` from real agent events.
