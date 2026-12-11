# Remote operations: support team guide

For first and second line support. You can request Level 1 commands. Level 2 and 3 need a Supervisor.

## What you can do
- Health snapshot, hardware status snapshot, cash status snapshot (read only), log collection, evidence bundle, network checks.
- Request a service or application restart (Level 2): a Supervisor approves.

## What nobody can do
Dispense or retract cash, handle cards, read or change PINs or encryption keys, run transactions, run arbitrary scripts or commands. If a vendor asks for one of these remotely, say no and send a field engineer.

## Checklist for a ticket
1. Find the terminal and its status.
2. Run a health snapshot, then a log collection for the failing component.
3. Attach the results to the ticket (the ServiceNow, Remedy or Teams link is created for you if integrations are on).
4. Restart only if the runbook says so, and note the command id in the ticket.
5. Verify afterwards with a second snapshot.

## Reading results
`Completed` means the agent finished, not that the problem is fixed. `TimedOut` means the terminal did not answer in time: do not assume the command ran. Ask an administrator to check the journal.

## Escalate
Audit warnings, repeated failures on many terminals, or any request that looks financial: call an administrator or the security team.
