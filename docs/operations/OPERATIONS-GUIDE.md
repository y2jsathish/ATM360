# ATM360 operations guide

For the operations team that runs ATM360 day to day. Deployment is in `docs/architecture/PHASE-15-DEPLOYMENT-GUIDE.md`; this guide covers what to watch, what normal looks like, and what to do when it is not.

## 1. Components and who owns what
| Component | Where | Normal state |
|---|---|---|
| Agent | Each ATM | Heartbeat every interval, buffered events 0 |
| Ingest API | Agent site (IIS) | `/health/ready` healthy, ingest 2xx |
| REST API and dashboard hub | User site nodes (IIS) | Healthy, WebSocket connections steady |
| Engines (alert, health, status) | User site, one leader | Exactly one node holds each leader lock |
| SQL Server | Database tier | Backups current, SQL Agent jobs succeeding |
| Live backplane | Redis, RabbitMQ or Azure SignalR | Reachable from every node |

## 2. Daily checks (10 minutes)
1. Run `deploy/sql/Verify-Deployment.sql` and read any WARN or FAIL. Schedule it and alert on FAIL.
2. `/health/ready` on each node.
3. SQL Agent job history: partition maintenance, retention, compression, audit chain verification.
4. Fleet summary in the dashboard: counts by Connectivity and Operational, ATMs not seen for more than 15 minutes, ATMs with buffered events.
5. Presence: `GET /api/v1/live/presence` (Supervisor) shows connections per node. A node with zero connections while others have many means the load balancer is not sending it traffic.
6. Disk free on data, log and backup volumes.

## 3. What each status means
**Connectivity** comes from heartbeat age: Connected, then Silent after 120 s, Disconnected after 15 minutes (the 9C engine uses 2 and 5 minutes by default; both are settings). **Operational** is the ATM's service state: InService, Degraded, OutOfService, Maintenance. With the 9C engine, one critical device down is Degraded and two are OutOfService; a tamper condition is always OutOfService. Status history for an ATM: `GET /api/v1/atms/{terminalId}/status-history`.

## 4. Routine procedures
**Change which engine writes status.** See deployment guide 18.2. Stop, change settings, restart the user site. Never run both.

**Planned maintenance on an ATM.** Set its maintenance window in ATM360 first so its status shows Maintenance and alerts are suppressed. Clear it afterwards.

**Add or remove a user-site node.** Add: deploy, start, confirm `/health/ready` and a presence row within 30 seconds. Remove: drain at the load balancer, wait for connections to fall, stop. Operators reconnect on their own.

**Rotate a backplane credential.** Change the environment variable on every node, recycle the app pools one at a time. Between nodes, cross-node pushes may be briefly missed; the dashboard recovers on its next refresh.

**Agent upgrade.** Publish the package, run the installer over the old one in waves. The previous package folder is the rollback.

**Retention.** Status history is purged hourly by the leader (default 90 days, `StatusProjection:HistoryRetention`). Event and audit retention are SQL Agent jobs.

## 5. Alerts you should expect to act on
| Symptom | Likely cause | First action |
|---|---|---|
| Many ATMs go Silent at once | Network or ingest site problem, not the ATMs | Check the agent site and its certificate chain before touching ATMs |
| One ATM Silent, others fine | ATM off, network, agent stopped | Check its last heartbeat and buffered count; contact the site |
| ATM Connected but status stays Unknown | No status writer is running | Run `Verify-Deployment.sql`; check the two settings in 18.2 and the engine log |
| Dashboard live updates stop for some operators | Backplane or one node down | Check presence per node and the backplane; REST pages still work |
| Ingest 429 responses | Rate limit reached | Check for a retry storm from a failed deployment; the limit protects SQL |
| Ingest 401/403 for one ATM | Certificate expired or wrong terminal | Reissue per the PKI section of the deployment guide |
| Quarantined events rising | ATM clocks wrong (events in the future or too old) | Compare agent clock offset in the heartbeat |
| Engine startup refused | Both status writers enabled, or `ConnectionStrings:Worker` missing | Fix the setting; the message says which |

## 6. Failure and recovery
| Failure | Effect | Recovery |
|---|---|---|
| User node crash | Its operators reconnect to another node and resync | Automatic; restart the node |
| Engine leader crash | Another node takes the lock within the lock timeout; status pauses briefly | Automatic |
| Backplane outage | Cross-node pushes lost; each node still serves its own clients; ingest unaffected | Restore the backplane; automatic reconnect (tested for RabbitMQ) |
| SQL Server failover | Ingest and API errors for the failover time; agents buffer and replay | Automatic after failover; confirm with `Verify-Deployment.sql` |
| Restore from backup | Audit hash chain no longer verifies until re-run | Run "ATM360 - Verify audit chain" manually |

## 7. Capacity notes
Measured here (lab, one SQL Server container): the 9C status cycle for 10,000 ATMs took 12.7 s the first time and 0.9 s at steady state; 1,000 simulated ATMs reported 5,693 events and 11,000 heartbeats with nothing lost. Neither is a production capacity figure. Re-measure with `tools/ATM360.LiveLoad` (operator connections) and the XFS simulator (ATM load) on production-like hardware before go-live.

## 8. Contacts and escalation
Fill in before go-live: first-line support, database owner, PKI owner, network owner, vendor contacts per vendor, and the on-call rota.
