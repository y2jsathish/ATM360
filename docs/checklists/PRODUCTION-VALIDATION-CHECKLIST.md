# Production validation checklist

Final validation before a pilot or production release. Complements, and does not replace, `02-PRODUCTION-READINESS-CHECKLIST.md`, `05-GO-LIVE-SIGNOFF-CHECKLIST.md` and `docs/deployment/GO-LIVE-CHECKLIST.md`. This one is organised by validation category and records a result for every line.

**Result column.** `Pass` means a named piece of evidence shows it. `Fail` means it was tried and did not hold. `Not run` means nobody has done it; that is the honest default and most lines are in that state. Written 2026-12-11. Nothing was compiled or executed while writing this file (no .NET SDK, Windows or PowerShell in the authoring sandbox); a `Pass` here that cites CI means the CI job of the merged pull request, which should be re-checked on the release commit.

## 1. Code

| Item | Result | Evidence | Owner |
|---|---|---|---|
| Solution builds with warnings as errors on the release commit | Not run | Re-check the `Build and test (.NET)` job on the release commit. Main was red from #70 to #75 and fixed by them | Release engineer |
| All unit and integration tests pass, none skipped | Not run | Same job; five real failures were fixed in #72 | Release engineer |
| Deployment script tests pass (`deploy/**/tests/Test-*.ps1`) | Not run | `Deployment scripts (offline tests)` job | Release engineer |
| `global.json` pins the SDK | Fail | Recommended in `docs/deployment/NET-PLATFORM-DECISION.md`; not present | Build owner |
| Event decoder class ids verified against the XFS spec | Fail | Class decoders (IDC, CDM, PTR, PIN, SIU) are unverified and off by default (`EVENT-FRAMEWORK-COMPLETE.md`) | XFS specialist |

## 2. Packages

| Item | Result | Evidence | Owner |
|---|---|---|---|
| Package versions pinned centrally; no known vulnerable package | Not run | Run `dotnet list package --vulnerable` | Build owner |
| Agent publish is self-contained win-x86 | Not run | `Build-AtmPackage.ps1`; first real build is open item A2 in `AGENT-ONLY-MSI.md` | Release engineer |
| Agent-only MSI builds, installs, upgrades, rolls back | Not run | `deploy/atm/installer/Atm360Agent.wxs` never built (A2, A5) | Release engineer |
| MSI and binaries are code-signed | Not run | Open item A3 | Security |

## 3. Database

| Item | Result | Evidence | Owner |
|---|---|---|---|
| Migrations apply to an empty database | Not run | `deploy/database` | DBA |
| `Verify-Deployment.sql` returns no FAIL | Not run | `deploy/sql/Verify-Deployment.sql` | DBA |
| Separate logins for ingest, api and worker | Not run | `deploy/sql/Create-DatabaseUsers.sql` exists | DBA |
| Backup and restore into another server name tested | Not run | Owner action in `02-` checklist | DBA |

## 4. Certificates

| Item | Result | Evidence | Owner |
|---|---|---|---|
| Agent CA chain and revocation mode decided | Not run | Deployment guide section 6 | Security |
| mTLS tested from a real ATM to the ingest site | Not run | Only simulator and test harness so far | Security |
| Certificate renewal path tested (Phase 18F) | Not run | Unit tests only | Fleet engineer |

## 5. IIS

| Item | Result | Evidence | Owner |
|---|---|---|---|
| Two sites with separate app pools | Not run | Deployment guide sections 5 and 18 | Operations |
| `/health/ready` reachable and wired to the load balancer | Not run | | Operations |
| TLS binding and HSTS in place | Not run | | Operations |

## 6. SQL

| Item | Result | Evidence | Owner |
|---|---|---|---|
| Sized for the expected fleet (see capacity model) | Not run | `PERFORMANCE-VALIDATION-RUNBOOK.md`, `Get-CapacityModel` | DBA |
| Exactly one status writer enabled and `cfg Status.ProjectionEngine` matches | Not run | Deployment guide 18.2 | DBA |
| Index and growth check after the 1,000-ATM run | Not run | Runbook scenario 1,000 | DBA |

## 7. Redis (live backplane)

| Item | Result | Evidence | Owner |
|---|---|---|---|
| `Live:Backplane` set on both sites; `Verify-Live.ps1` passes | Not run | `deploy/live/Verify-Live.ps1` | Operations |
| Backplane outage does not fail ingest | Pass | 15A relay tests (repository) | Developer |
| Failover drill: kill a node and the backplane under load | Not run | 15A design section 8 | Operations |

## 8. Agent

| Item | Result | Evidence | Owner |
|---|---|---|---|
| Agent starts on a real DN ATM, XFS manager started, devices connected | Pass | DN200V run 2026-12-11: 4 of 4 connected (`vendor-lab/DN/EventCaptures/agent-heartbeat.json`) | XFS specialist |
| Agent run longer than one minute | Not run | 24-hour soak (GEN-005) | XFS specialist |
| XFS manager restart recovery | Not run | GEN-004 | XFS specialist |
| Monitoring does not disturb 200 transactions | Not run | GEN-006 | XFS specialist |
| Card reader decode correct (no false jam) | Fail | Idle reader decoded as jammed and retain bin full; field findings 5.1 | XFS specialist |
| Message pump self-test passes on the target OS | Not run | `ResilientMessagePump`; not compiled or run on Windows by the author | XFS specialist |
| Agent-only install and rollback rehearsed on a lab ATM | Not run | Open item A5 | Release engineer |

## 9. Projection

| Item | Result | Evidence | Owner |
|---|---|---|---|
| 10,000-ATM first projection cycle under target | Pass (in process) | 9C result: 12.7 s first cycle, 0.9 s steady. Not a capacity test against a real SQL Server | Developer |
| Projection verified against a real server | Not run | Gap G2 in the performance runbook | Developer |

## 10. Fleet

| Item | Result | Evidence | Owner |
|---|---|---|---|
| Inventory differ keeps recorded values when the Agent reports blank | Pass | Fixed and tested in #72 | Developer |
| Firmware, configuration, release rings approval flow | Pass (tests) | `FleetFirmwareEndpointTests`, `ServiceTests` | Developer |
| Fleet operations tried on a real ATM | Not run | | Fleet engineer |

## 11. Remote operations

| Item | Result | Evidence | Owner |
|---|---|---|---|
| Recovery action policy set (`Set-Atm360AgentRecovery.ps1`) | Not run | `deploy/remote-operations` | Operations |
| A remote action executed on a real ATM with audit entry | Not run | | Operations |
| Restricted operator cannot act outside scope | Pass (tests) | Scope and hub tests | Developer |

## 12. Alerting

| Item | Result | Evidence | Owner |
|---|---|---|---|
| Real DN events raise conditions | Pass | Safe door and dispenser events produced conditions in the DN200V Agent run | XFS specialist |
| False alert rate within 0.05 per ATM-day | Not run | Needs the pilot (`pilot.json` is zeros) | Pilot lead |
| Notification channel delivers to a real recipient | Not run | | Operations |

## 13. Dashboard

| Item | Result | Evidence | Owner |
|---|---|---|---|
| WPF dashboard connects to a real server with live updates | Not run | Phase 10, 15A | Developer |
| Dashboard load at 1,000 connected operators or ATMs | Not run | Runbook scenario, `ATM360.LiveLoad` | Developer |

## 14. Vendor certification

| Item | Result | Evidence | Owner |
|---|---|---|---|
| DN certification at least 95% with all mandatory cases closed | Fail | 0 of 54 applicable, 44 mandatory open (`vendor-lab/summary.json`) | Lab lead |
| DN pilot: 5 or more ATMs, 14 or more days | Not run | `vendor-lab/DN/pilot.json` all zeros | Pilot lead |
| NCR, Hyosung, GRG, OKI | Not run | See `docs/xfs-platform/MULTI-VENDOR-READINESS.md` | Lab lead |

## 15. Load testing

| Item | Result | Evidence | Owner |
|---|---|---|---|
| Profiles 1, 10, 100 run with the runbook | Not run | `deploy/perf/Invoke-PerfScenario.ps1` | Performance owner |
| Profiles 1,000 and 10,000 run against a production-like server | Not run | Phase 15C result was in process and is not capacity | Performance owner |
| Thresholds P-001 to P-014 replaced by agreed limits | Not run | Gap G5; current values are proposals | Product owner |

## 16. Security

| Item | Result | Evidence | Owner |
|---|---|---|---|
| No secrets in repository | Pass | Checked per phase; env-only secrets | Security |
| No PIN or key material read by monitoring | Pass (design) | Explorer safety audit on DN200V: only StartUp, CreateAppHandle, Open, GetInfo, FreeResult. Case PN-004 for evidence leaks not yet run | Security |
| Penetration test or equivalent review | Not run | | Security |
| Identity provider configured with roles and scope claims | Not run | Deployment guide section 8 | Security |

## 17. Disaster recovery

| Item | Result | Evidence | Owner |
|---|---|---|---|
| Restore of SQL backup rehearsed with RTO and RPO measured | Not run | | DBA |
| Agent journal replays after a long outage | Pass (simulator) | Agent buffering and server de-dup tests | Developer |
| Site failover | Not run | | Operations |

## 18. Rollback

| Item | Result | Evidence | Owner |
|---|---|---|---|
| Agent-only rollback script tested on a real MSI | Not run | `Rollback-Atm360AgentOnly.ps1` has offline tests only | Release engineer |
| Server rollback (previous release folder, database compatible) | Not run | | Operations |
| Message pump fallback does not need a rollback to recover | Not run | Not exercised on Windows | XFS specialist |

## Summary

| Category | Pass | Fail | Not run |
|---|---|---|---|
| 1 Code | 0 | 2 | 3 |
| 2 Packages | 0 | 0 | 4 |
| 3 Database | 0 | 0 | 4 |
| 4 Certificates | 0 | 0 | 3 |
| 5 IIS | 0 | 0 | 3 |
| 6 SQL | 0 | 0 | 3 |
| 7 Redis | 1 | 0 | 2 |
| 8 Agent | 1 | 1 | 5 |
| 9 Projection | 1 | 0 | 1 |
| 10 Fleet | 2 | 0 | 1 |
| 11 Remote operations | 1 | 0 | 2 |
| 12 Alerting | 1 | 0 | 2 |
| 13 Dashboard | 0 | 0 | 2 |
| 14 Vendor certification | 0 | 1 | 2 |
| 15 Load testing | 0 | 0 | 3 |
| 16 Security | 2 | 0 | 2 |
| 17 Disaster recovery | 1 | 0 | 2 |
| 18 Rollback | 0 | 0 | 3 |

"Pass (tests)", "Pass (in process)", "Pass (design)" and "Pass (simulator)" count as Pass above, with the qualifier carrying the limit of the evidence.
