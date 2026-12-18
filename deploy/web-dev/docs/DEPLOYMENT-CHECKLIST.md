# ATM360 Web DEV deployment checklist

Tick only what was actually done and observed. Initial, date, host.

## Before
- [ ] ATM360 DEV server healthy (`/health/ready` on 5002 = 200), WPF dashboard receives live updates
- [ ] ASP.NET Core 10 runtime installed
- [ ] Port 5003 free (or another approved port chosen; not 5001/5002)
- [ ] Server certificate present in LocalMachine\My, valid more than 14 days
- [ ] Parameters file filled; no secret in it
- [ ] DEV token file created and readable by administrators only (DevToken) / Entra registration done and secret set (Entra)
- [ ] Approval obtained if any existing certificate, service, database or port has to change (the installer needs none)

## Install
- [ ] `Install-ATM360Web.ps1 -DryRun` read and understood
- [ ] Install completed, `install-state.json` written
- [ ] `Verify-ATM360Web.ps1` exit code 0 (paste the table into the record)

## Functional smoke (browser)
- [ ] Sign-in works; wrong or missing token is rejected (401 banner, no data)
- [ ] Overview totals equal the WPF dashboard
- [ ] DN200V-LAB01: five devices, each with state and alarm
- [ ] Heartbeat time moves; stopping the agent shows Silent then Disconnected within the projection thresholds
- [ ] Live indicator: Live; stop the UserSite briefly: Offline and stale banner; start it: recovers without reload
- [ ] CIM: "Not available" (until Agent publishes snapshots)
- [ ] Acknowledge an alert as an Operator; the same action as a Viewer is not offered

## Regression
- [ ] ATM360-AgentSite and ATM360-UserSite unchanged and running; ports 5001/5002 unchanged
- [ ] WPF dashboard still connects and updates

## Rollback rehearsal
- [ ] `Rollback-ATM360Web.ps1` (needs two releases) returns to the previous release; Verify passes
- [ ] `Rollback-ATM360Web.ps1 -Remove -DryRun` lists only web items
