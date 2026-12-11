# Go-live checklist (Phase 19)

How to read the marks (same convention as `docs/checklists/`): **[x]** is verified in this repository, and the evidence column names the test or file. **[ ]** is open: it needs a server, an ATM, a lab or a person, and nobody has done it. Nothing is pre-approved. Each open line needs a name and a date when closed.

This list sits on top of the existing gates: `docs/checklists/02-PRODUCTION-READINESS-CHECKLIST.md`, `03-VENDOR-READINESS-CHECKLIST.md`, `04-LARGE-SCALE-DEPLOYMENT-CHECKLIST.md`, `05-GO-LIVE-SIGNOFF-CHECKLIST.md`. It adds what Phase 19 contributes: the packages and procedures.

## A. Deployment checklist (per environment, in order)

| Done | Item | Evidence or owner |
|---|---|---|
| [ ] | Change approved, window announced, no freeze | Change manager |
| [ ] | Release version equals `deploy/VERSION` and the tag; release manifest saved | Release manager |
| [ ] | **Artifacts are signed** and the signing certificate is the approved one | Release manager. Signing is not provided by Phase 19 |
| [ ] | `Verify-ReleasePackage.ps1` OK on every copied package | Operator |
| [ ] | Prerequisites installed (Hosting Bundle, sqlcmd) and recorded | Platform operator |
| [ ] | Certificates in place: site TLS, CA chain, probe certificate, SQL certificate; expiry over 30 days | PKI owner |
| [ ] | gMSAs created; the two site identities differ | Platform operator |
| [ ] | Database created or upgraded with `Deploy-Database.ps1`; pre-upgrade backup exists; `Validate-Database.ps1` no FAIL | DBA |
| [ ] | `Configure-SqlServer.sql` and `Create-BackupJobs.sql` applied; backup jobs ran once | DBA |
| [ ] | **A restore was proven** with `Test-Restore.ps1`, date and duration recorded | DBA |
| [ ] | Server nodes installed with `-DryRun` reviewed, then for real; user-site nodes one at a time; agent site last | Platform operator |
| [ ] | `Verify-Atm360Server.ps1` no FAIL on every node (`-MultiNode` where applicable) | Platform operator |
| [ ] | Redis reachable and `Live__Redis__ConnectionString` set where used | Platform operator |
| [ ] | Load balancer is TCP pass-through; idle timeout over 120 s; probes green | Platform operator |
| [ ] | Identity provider roles and scope claims configured | Identity owner |
| [ ] | Rollback package built for this pair of releases and stored where an incident can reach it | Release manager |

## B. Smoke test checklist (after every deployment)

| Done | Test | Expected |
|---|---|---|
| [ ] | `/health/live` and `/health/ready` on every user node; agent site probe with certificate | 200 |
| [ ] | Sign in to the dashboard as a Viewer and as an Administrator | Correct scope; no data outside scope |
| [ ] | A lab or simulator ATM sends heartbeats and an event | Appears on the dashboard within one heartbeat interval |
| [ ] | Raise and clear a test condition | Alert created, notified, resolved |
| [ ] | Dashboard live updates on node 1 reflect a change made through node 2 | Cross-node push works (backplane) |
| [ ] | `Verify-Deployment.sql` and `99_Validate.sql` | No FAIL |
| [ ] | Stop one user node, then one agent node | Traffic continues; no data loss for ATMs |
| [ ] | Backup job and log backup ran after deployment | Files present, `VERIFYONLY` passed |
| [ ] | Certificate expiry report and Fleet inventory load | Pages load, expected counts |

## C. ATM validation checklist (lab and pilot ATMs)

| Done | Item | Evidence or owner |
|---|---|---|
| [ ] | Machine is a lab or approved pilot ATM; application-control policy allows the signed package | Lab engineer |
| [ ] | Client certificate imported with private key; CN equals TerminalId; chain trusted | `Install-Atm360Lab.ps1` certificate checks |
| [ ] | `Install-Atm360Lab.ps1 -DryRun` reviewed, then installed | Lab engineer |
| [ ] | `Verify-Atm360Lab.ps1`: integrity, **lab restrictions (remote operations and self-healing off)**, service, heartbeat all PASS | Lab engineer |
| [ ] | The ATM application and XFS layer were not stopped, restarted or changed by the install | Lab engineer |
| [ ] | The Explorer was used read-only; captures exported and hashed with `add-evidence` | `vendor-lab/<vendor>/procedure.md` |
| [ ] | Vendor certification `validate` and `report` run; verdict recorded (today every vendor is NotCertified) | Vendor readiness checklist |
| [ ] | Rollback rehearsed on one machine (`Rollback-Atm360Lab.ps1`) | Lab engineer |
| [ ] | 24-hour soak with the ATM application running; no effect on transactions | DN-GEN-005 and 006, per vendor |

## D. Production readiness (Phase 19 additions)

| Done | Item | Evidence or owner |
|---|---|---|
| [ ] | `Verify-Atm360Server.ps1` no FAIL and no unexplained WARN (TLS 1.0/1.1 disabled via `Set-TlsHardening.ps1`, rehearsed on UAT) | Platform operator |
| [ ] | Failover test on UAT: SQL listener, one user node, one agent node, Redis; error window recorded | `SERVER-PACKAGE.md` section 9 |
| [ ] | RPO and RTO targets confirmed or replaced (proposed: 15 minutes and 4 hours) and shown by the restore test | DBA and business owner |
| [ ] | Decision recorded: IIS only, or Windows service host (code change) | Owner. Phase 19 delivered IIS only |
| [ ] | Backplane choice recorded (Redis, Azure SignalR, RabbitMQ) | Open decision in `05-GO-LIVE-SIGNOFF-CHECKLIST.md` |
| [ ] | Penetration test or equivalent review of the deployed topology, including the agent zone | Security team |
| [ ] | Operations trained on this runbook; on-call confirmed | Operations manager |
| [x] | Database scripts run in the right order; sample data is Dev-only; upgrade needs a backup in UAT and Production | `deploy/database/tests/Test-DatabasePackage.ps1` |
| [x] | Server configuration generated from the examples passes the production rules and holds no secret; 14 violations are rejected | `deploy/server/tests/Test-ServerPackage.ps1` |
| [x] | Lab configuration cannot enable remote operations or self-healing, requires HTTPS and a certificate thumbprint, holds no secret | `deploy/atm/tests/Test-AtmPackage.ps1` |
| [x] | Release version must equal the tag and `deploy/VERSION`; packages carry hashes; a changed or extra file fails verification | `deploy/installers/tests/Test-Release.ps1` |

## E. Rollback checklist

| Done | Item | Evidence or owner |
|---|---|---|
| [ ] | Trigger agreed beforehand (for example: smoke test failure, error rate, data problem) and who decides | Change manager |
| [ ] | Decision recorded: application only, or schema too (restore loses data since the backup) | Change owner |
| [ ] | Rollback package verified (`Verify-ReleasePackage.ps1`) and reachable offline | Release manager |
| [ ] | Wave paused; ATMs that received the new agent listed | Lab engineer |
| [ ] | Agent site rolled back, then user nodes one at a time; `Verify-Atm360Server.ps1` | Platform operator |
| [ ] | ATM or lab rollback done newest wave first; `Verify-Atm360Lab.ps1` | Lab engineer |
| [ ] | If restoring the database: all sites and agents stopped, `Rollback-Database.ps1`, `Validate-Database.ps1`, audit chain job, restart | DBA |
| [ ] | Smoke tests pass on the old version; incident notes written | Operations |
| [ ] | **Rollback was rehearsed on UAT before go-live** | Platform operator, lab engineer |

## F. Sign-off

| Role | Name | Date | Notes |
|---|---|---|---|
| Release manager | | | |
| DBA | | | |
| Platform operator | | | |
| Security | | | |
| Operations | | | |
| Business owner | | | |
