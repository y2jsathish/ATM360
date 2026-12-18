# ATM360.Api update package (0.4.0-dev)

Updates the **ATM360.Api program files** on the DN200V lab server so the web portal 0.4.0-dev stops showing "API older than portal" (Devices, Events, Quarantine, fleet trends, fault trend, server-side fleet sorting, live heartbeat and health push).

**Status: written on Linux, never run on Windows.** The API code and its tests were executed (see `docs/web/06-TEST-REPORT.md`); the 7 SQL-backed endpoint tests for the new routes were **skipped** (no SQL Server in the build environment). The three scripts here were only parse-checked. Run `-DryRun` first.

**0.4.0-dev adds cash provenance (G-08).** A second optional database script, `database\34_CashProvenance.sql` (a `Source` column on three cash tables and one optional parameter on the two cash ingest procedures), lets the portal label cash values Live hardware, Replay, Test data or Source not recorded. **The update scripts never run it either.** Without it nothing breaks: cash ingest (including today's agent, which sends no source) and the cash reads behave as before and the portal shows no label. Apply 33 and 34 in order, on a copy first. Rollback: `database\Rollback_34_CashProvenance.sql`. The agent was not changed, so until an agent sends a source every value reads "Source not recorded". The script was never run on SQL Server.

**0.3.0-dev adds alert assignment and comments (G-05).** It needs one database script, `database\33_AlertWorkflow.sql` (adds two nullable columns to `alr.Alerts`, a new table `alr.AlertComments`, three history action names and `INSERT` on that table for `atm360_api`). **The update scripts never run it.** Apply it yourself, first on a copy of the lab database: `sqlcmd -S <server> -d ATM360 -E -b -I -v DatabaseName=ATM360 -i 33_AlertWorkflow.sql`. Without it the update is still safe: the existing alert pages and commands work as before, and only assignment and comments answer 503 with a message naming the script. Rollback: `database\Rollback_33_AlertWorkflow.sql`. Nothing here was executed against SQL Server.

**0.2.1-dev fixed a defect found on the lab with 0.2.0-dev:** `GET /api/v1/devices` answered 500 because EF Core could not translate the filtered/sorted query (the log said "The LINQ expression ... could not be translated"). The query was rewritten; a new offline test now makes EF translate it to SQL for all 9 sort fields in both directions (it failed on the old query shape and passes now). It proves translation, not result rows: the result-checking tests still need SQL Server. Apply this package over 0.2.0-dev with the same steps; the previous release stays for rollback.

## What it changes, and what it never touches
| Changes | Never touched |
|---|---|
| A new folder `C:\ATM360\user\releases\<version>` (copy of the new API) | Database, schema, permissions (no SQL runs) |
| The `C:\ATM360\user\current` junction (points at the new release) | Ports 5001 / 5002, firewall, certificates, signing keys |
| Restart of service `ATM360-UserSite` | Service account, service environment variables, `appsettings` content (copied from the running release) |
| | `ATM360-AgentSite` (unless you pass `-Site Agent` or `Both`), the agent, WPF dashboard |

The old release folder is kept, so rollback is one command. The update **rolls itself back** if `/health/ready` is not 200 within 90 seconds.

## Steps (elevated PowerShell on the server)
```powershell
# 1. unzip ATM360-Api-Update.zip, check SHA256SUMS.txt
cd C:\ATM360-api-update\scripts
.\Update-ATM360Api.ps1 -DryRun                      # prints the plan, changes nothing
.\Update-ATM360Api.ps1 -HostName desktop-8fpju0l    # User site only (the portal's API). Takes about a minute.
.\Verify-ATM360ApiUpdate.ps1 -HostName desktop-8fpju0l                 # new routes answer 401, not 404
.\Verify-ATM360ApiUpdate.ps1 -HostName desktop-8fpju0l -ApiToken <dev token>   # new routes answer 200
```
Then reload the portal: the "API older than portal" notes disappear.

## Rollback
```powershell
.\Rollback-ATM360Api.ps1 -DryRun
.\Rollback-ATM360Api.ps1 -HostName desktop-8fpju0l          # previous release; or -Version <folder name>
```
The portal then shows "API older than portal" again; nothing else changes. The database is never involved, so there is nothing to restore.

## Things to know
* **Quarantine page stays empty-with-a-message** until the optional grant `docs\Grant-QuarantineRead.sql` is applied by a DBA. That is a permission change and needs your approval; this package does not apply it. Everything else works without it.
* **Live heartbeat push** is sent by the process that receives the heartbeat (the Agent site). It reaches portal users only if the lab's live backplane connects the two sites. If it does not, the portal still shows the latest heartbeat on each refresh; to be verified on the lab, not assumed.
* Health-change push comes from the health scoring service, which runs in the User site (`HealthScoring:Enabled` is already true in the DEV template).
* Updating the **Agent site** is optional and not needed for the portal. If you do it, do it in a quiet period: agents' uploads are refused briefly during the restart and retried by the agent.
* A release folder is named by version. Running the update twice with the same package creates `0.4.0-dev-<yyyyMMddHHmm>`.
* Releases older than the newest three are not deleted by this package; remove them by hand if disk space matters.
* Log of each run: `C:\ATM360\logs\api-update.jsonl` (no tokens or secrets are written).
