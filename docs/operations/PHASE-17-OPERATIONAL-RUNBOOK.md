# Remote operations: operational runbook

For the operations team. Procedures marked "unverified" have not been run on real hardware.

## Routine requests

1. Operator opens the **Operations** view, picks a terminal, picks a command type from the list (only enabled types appear), fills the form, gives a reason.
2. Level 1 runs at once. Level 2 and 3 show Pending until the Supervisors approve.
3. Watch the state: Pending, Accepted, Executing, Completed, Failed, Canceled, TimedOut. Results and evidence are attached to the command.
4. Cancel a command that has not started with **Cancel**.

## Incident procedures

| Situation | Action |
|---|---|
| Terminal offline | Check the heartbeat and the last poll time. No command can reach it; do not retry. Dispatch a field engineer. |
| Command stuck in Pending | It needs approvers. Pending commands expire after 30 minutes (approval) or 1 hour (queue). |
| Command Failed | Read the failure reason and the agent journal evidence. Do not re-run a Level 2 command twice without checking the service state. |
| Many commands failing | Disable the command type in `EnabledCommandTypes`, then investigate. |
| Audit verify reports a break | Security incident. Stop approvals (`Enabled=false`), preserve the database and key file, call security. |
| Self-healing loops | Check the cooldown and the hourly limit. Use the kill switch, then remove the action from the site's `AllowedAutoActions`. |
| Integration dead letters | `GET /api/v1/operations/integrations/dead-letters`. Fix the target, then resubmit by hand; dead letters are not replayed automatically. |
| Agent restarts itself repeatedly | Check the SCM recovery settings (`deploy/remote-operations/Set-Atm360AgentRecovery.ps1`). Self-restart exits non-zero and relies on them. |

## Change freeze

With `RespectChangeFreeze=true`, Level 2 and 3 requests wait during a freeze. Level 1 stays available. There is no freeze table; confirm your site policy in the lab.

## Evidence

Evidence bundles are signed ZIPs with a chain of custody. Download from the command detail. Verify the signature before sharing. Retention is 90 days by default (`EvidenceRetentionDays`). There is no legal-hold feature: copy bundles you must keep to your case system.

## Monitoring the platform

Watch: audit verify result (daily), commands Failed/TimedOut ratio (analytics view), dead letters, evidence disk usage against `MaxEvidenceTotalGigabytes`, certificate expiry.
