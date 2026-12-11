# ATM360 deployment and operations runbook

Phase 19, PR 5. For the people who install, upgrade and run ATM360. It strings together the scripts of the five packages (database, developer, ATM lab, server, release) in the order they must run. Nothing here has been run on real servers or ATMs; rehearse each procedure on LAB and UAT first and correct this document with what you learn.

Roles: **Release manager** (owns the version and artifacts), **DBA**, **Platform operator** (IIS, load balancer, Redis), **PKI owner** (certificates), **Lab engineer** (ATM lab machines), **Change manager** (approves the window).

## 1. Command index

| Task | Script | From |
|---|---|---|
| Build everything | `deploy/installers/New-ReleaseLayout.ps1` | repo |
| Check a package after copying | `Verify-ReleasePackage.ps1` | package root |
| Create or upgrade the database | `Deploy-Database.ps1 -Mode Create / Upgrade` | database package |
| Validate the database | `Validate-Database.ps1` | database package |
| Restore the database (rollback) | `Rollback-Database.ps1` | database package |
| Install or upgrade a server node | `Install-Atm360Server.ps1` | server package `scripts\` |
| Roll back a server node | `Rollback-Atm360Server.ps1` | server package `scripts\` |
| Check a server | `Verify-Atm360Server.ps1` | server package `scripts\` |
| Prove a backup restores | `Test-Restore.ps1` | server package `scripts\` |
| Install, check, roll back a lab ATM | `Install-`, `Verify-`, `Rollback-Atm360Lab.ps1` | lab package `scripts\` |
| Plan an upgrade or rollback | `New-ReleasePlanPackage.ps1` | repo |

Always run a script with `-DryRun` (or `-WhatIf`) first and read the plan.

## 2. First installation (new environment)

1. **Prepare** (DBA, platform operator, PKI owner): SQL Server 2022 with SQL Agent; two web servers per site role (production) or one (lab); Redis if more than one user-site node; gMSAs for the two site identities and the SQL logins; server and CA certificates; DNS and the load balancer (TCP pass-through; `SERVER-PACKAGE.md` section 5).
2. **Verify the package**: copy it, run `Verify-ReleasePackage.ps1`. Stop on any FAIL.
3. **Database**: edit file sizes in `00_Create_Database.sql` to your disks. `Deploy-Database.ps1 -Mode Create -Environment <env> ... -DryRun`, then without it. Run `sql\Configure-SqlServer.sql` and `sql\Create-BackupJobs.sql`. Register ATMs (`deploy-sql\Register-Atms.sql`). `Validate-Database.ps1` must show no FAIL.
4. **Prove restore now**: take a full backup, run `Test-Restore.ps1`. Do not continue until it passes.
5. **Server**: for each user-site node then each agent-site node, `Install-Atm360Server.ps1 -DryRun`, then for real. Set the machine variable `Live__Redis__ConnectionString` first when a backplane is used. Then `Verify-Atm360Server.ps1`. Start the agent site last.
6. **Identity provider**: roles and scope claims per Phase 15, section 8.
7. **Lab machines / ATMs**: `Install-Atm360Lab.ps1` per machine (lab) or `Install-Atm360Agent.ps1` per ATM (production waves), each followed by its verify.
8. **Smoke tests** and sign-off: `GO-LIVE-CHECKLIST.md`.

## 3. Upgrade

1. Build the plan for the real pair of releases: `New-ReleasePlanPackage.ps1 -Direction Upgrade -FromVersion <running> -ToVersion <new>`. Read `UPGRADE-PLAN.md`.
2. Rehearse on UAT with the same artifacts; record the duration and any manual step.
3. Change window, announced, no freeze (Fleet change management). Confirm the last restore test is recent.
4. Follow the plan in order. The fixed order is: **database backup and upgrade, user-site nodes one at a time, agent site last, then ATM or lab waves** (lab first, pilot next, the rest later). Do not start the next step until the check passes. Stop at the first FAIL.
5. Smoke tests. Record the outcome on the change.

Why the database goes first: upgrade scripts only add objects, so the old release keeps working against the new schema. This is what makes the next section cheap.

## 4. Rollback

Decide first: **is the problem the application or the schema?** Almost always the application. Rolling back files is a path change; restoring the database loses data.

1. Stop the wave if ATMs are being updated; mark the change as rolling back.
2. Agent site: `Rollback-Atm360Server.ps1 -Site Agent`; user-site nodes one at a time: `-Site User`. Run `Verify-Atm360Server.ps1`.
3. ATM or lab machines that received the new agent, newest wave first: `Rollback-Atm360Lab.ps1` (uninstalls the new MSI, reinstalls the kept previous one, restores the configuration, verifies).
4. **Only if the schema change itself is the cause**: stop every site and every agent, then `Rollback-Database.ps1 -ConfirmDatabaseName <db>` with the pre-upgrade backup, `Validate-Database.ps1`, run the "ATM360 - Verify audit chain" job, restart. Data written since the backup is lost; the agents' local journals re-send what they still hold.
5. Smoke tests, then write what failed in the change record. Build a rollback package ahead of time with `New-ReleasePlanPackage.ps1 -Direction Rollback` so the older artifacts and the plan are in one verified zip.

## 5. Routine operations

| When | What | Tool |
|---|---|---|
| Continuous | Health probes on both balancers; SQL Agent job failures; disk free on data, log and backup volumes; alert delivery | `/health/ready`, monitoring |
| Daily | `Validate-Database.ps1`; backup job results; dashboard shows live ATMs and recent heartbeats; certificates expiring within 60 days (Fleet certificate register) | scripts, dashboard |
| Weekly | `Verify-Atm360Server.ps1` on every node; review quarantined events; patch window plan | scripts |
| Monthly | `Test-Restore.ps1`; review RPO/RTO evidence; rotate logs; review user access | scripts |
| Quarterly | Failover test on UAT (SQL listener, a node, Redis); review hardening checklist; renew trust stores | `SERVER-PACKAGE.md` section 9 |

## 6. Certificate renewal

- **ATM client certificates**: renewal tracker starts 60 days before expiry. Issue, import into `LocalMachine\My` on the ATM with the key ACL for the service account, update `Transport:CertificateThumbprint`, restart, `Verify-Atm360Lab.ps1`. Roll out in waves; expired certificates stop all reporting from that ATM (the journal holds events, 7 days or 1 GB).
- **Site TLS**: import the new certificate, rebind in IIS (`Install-Atm360Server.ps1` with the new thumbprint, same version, is idempotent), `Verify-Atm360Server.ps1`.
- **CA chain**: add the new CA to the agent-site trust stores **before** issuing certificates from it.

## 7. Incident quick reference

| Symptom | First checks | Likely action |
|---|---|---|
| Nothing reports from any ATM | Agent site `Verify -ProbeCertificateThumbprint`; CA chain; CRL reachable; clocks | Restore CRL access; if urgent and approved, `AgentRevocationMode` change is a documented exception, not a fix |
| One ATM silent | Its heartbeat file, certificate expiry, clock, network | `Verify-Atm360Lab.ps1` on it; renew certificate |
| Dashboard not live on some nodes | `Live:Backplane`, Redis reachable, environment variable present | Fix Redis; nodes still serve their own clients meanwhile |
| API 503 or `/health/ready` fails | SQL reachable, listener, login, `Encrypt` certificate | Fail over or fix connectivity; agents buffer |
| Alerts not firing | Leader election (one node holds the lock), alert rules enabled, `Verify-Deployment.sql` | Restart the leader node's pool if it holds a dead lock session |
| Slow ingest or timeouts | SQL waits, log disk, partition job ran (future partitions) | Run the partition job; check disk |
| Everything fails after an upgrade | `Verify-*`, release folder in use, config diff | Section 4 rollback |

For remote operations and self-healing incidents use the Phase 17 operational runbook; for DR use the Phase 17 disaster recovery guide and `SERVER-PACKAGE.md` sections 8 and 9.

## 8. Environments

| | DEV | LAB | UAT | PRODUCTION |
|---|---|---|---|---|
| Install by | Developer package | Lab package + one server | Server package, two user nodes | Server package, separate zones |
| Database | Docker/LocalDB, sample data | Shared lab SQL, no sample data | AG listener, backups on | AG, full strategy |
| Deploy gate | none | person | reviewers | reviewers + change window |
| Parameters file | none | `environments\lab` | `environments\uat` | `environments\production` |
