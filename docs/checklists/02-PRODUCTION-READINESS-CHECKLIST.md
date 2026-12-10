# Production readiness checklist

Gate before the first production ATM reports.

How to read the marks: **[x]** is verified in this repository (the evidence column names the test or file). **[ ]** is open: it needs a lab, a customer system or a person's decision, and nobody has done it.

## Platform

| Done | Item | Evidence or owner |
|---|---|---|
| [ ] | SQL Server sized, backups configured, a restore tested into another server name | Owner: DBA |
| [ ] | Both IIS sites deployed with separate app pools and separate database logins (ingest, api, worker) | Deployment guide sections 5 and 18 |
| [ ] | TLS certificates, the agent CA chain and revocation mode decided and tested with a real ATM | Deployment guide section 6. Never exercised against a real mTLS path |
| [ ] | Exactly one status writer enabled (Phase 16 sweep or 9C engine) and `cfg Status.ProjectionEngine` matches | Deployment guide 18.2; `Verify-Deployment.sql` |
| [ ] | `Live:Backplane` set on both sites and the verify script passes | `deploy/live/` |
| [x] | `Verify-Deployment.sql` exists and checks the new objects and settings | `deploy/sql/Verify-Deployment.sql` |

## Security

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | No secrets in the repository or the database; secrets come from environment variables | Checked per phase; RabbitMQ and Redis passwords are environment-only |
| [x] | Scope rules stop a restricted operator joining a coarser live group | LiveGroups and hub tests |
| [x] | No PIN or key material is ever read by monitoring; certification case PN-004 checks evidence for leaks | Catalogue case, per vendor |
| [ ] | Penetration test or equivalent security review | Owner: security team |
| [ ] | Identity provider configured with the roles and scope claims | Deployment guide section 8 |

## Resilience

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | Agent buffers and replays during network loss; server de-duplicates on EventId | Simulator integration tests |
| [x] | Backplane outage does not fail ingest (publish is best effort and bounded to 2 s) | 15A design; relay tests |
| [ ] | Failover drills: kill a user node, the engine leader, the backplane and SQL under load | Procedure in the 15A design doc, section 8 |

## Observability

| Done | Item | Evidence or owner |
|---|---|---|
| [ ] | `Verify-Deployment.sql` scheduled with alerting on FAIL | Owner: operations |
| [ ] | `/health/ready` wired to the load balancer and monitoring | Owner: operations |
| [ ] | On-call rota and escalation filled in | Operations guide, section 8 |
