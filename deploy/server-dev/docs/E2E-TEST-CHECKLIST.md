# End-to-end test checklist (Phase S8)

`tests\Invoke-DN200VEndToEnd.ps1` plays the DN200V agent with a real client certificate against a running server and prints PASS/FAIL with the evidence from the server's own responses. It is a **replay**: it does not talk to the real ATM. Run the real-ATM steps by hand afterwards (last section).

Short timers are needed so connectivity changes inside a minute. In the user-site configuration (DEV only) set `StatusProjection:Interval=00:00:02`, `SilentAfter=00:00:10`, `DisconnectedAfter=00:00:20`, restart the service, and put the values back afterwards.

| Id | Step from the brief | What is checked |
|---|---|---|
| E01-E06 | 1 Agent connects | mTLS health with the agent certificate (control), no certificate refused, certificate from another CA refused, other terminal's id 403, user token cannot ingest, API refuses no token |
| E10-E12 | 2 heartbeat, 3 SQL stores it | heartbeat 200; last-seen and Connected read back; **heartbeat alone leaves Operational Unknown** |
| E20-E22 | 4 five device statuses, 5 projection | 6 events accepted; five devices Online; InService; ATM health is a separate record |
| E30-E32 | 6 dashboard | fleet and ATM hub groups joined; status changes, alerts and accepted events are pushed; disconnect and reconnect are pushed |
| E40-E43 | 7 hardware events, 8 alerts | CashLow/PaperOut accepted and readable; alerts raised; ATM Degraded for the right reason |
| E50-E52 | 9 recovery | cleared events; InService; alerts auto-resolve |
| E60-E61 | 12 replay | re-sent batch: 0 accepted, all duplicates; no repeated event id |
| E70-E72 | cash | CIM snapshot of units 5, 8, 9, 10 stored exactly, capacity null |
| E80-E84 | 10 disconnect, 11 reconnect | Silent, then Disconnected; last state kept and flagged stale; heartbeat restores Connected; new events accepted |

## Real ATM (manual, after the replay passes)
1. Install `client-DN200V-LAB01.pfx` on the DN200V (`LocalMachine\My`), merge the Transport example, restart Agent 0.3.0.
2. Within 30 s the ATM shows Connected with a fresh last-seen; five devices appear with their states.
3. Stop the agent service: Silent then Disconnected on the dashboard. Start it: Connected and buffered events arrive in order with no duplicates.
4. Open the receipt printer cover or remove paper (no cash handling): PaperOut/PaperLow condition and alert, then recovery.
5. Do **not** run financial transactions or remote commands.

## Running the replay on the installed server
`powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Invoke-ReplayOnThisServer.ps1` from an elevated window (needs PowerShell 7 for the replay itself).
It adds short status timers to the user site, runs `tests\Invoke-DN200VEndToEnd.ps1`, and restores the normal timers. Machine-side steps for the real ATM: `docs\DN200V-AGENT-SETUP.md`.
