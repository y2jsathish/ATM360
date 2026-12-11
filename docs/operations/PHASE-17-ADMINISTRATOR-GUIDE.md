# Remote operations: administrator guide

Audience: platform administrators. Everything here is **off by default**. Nothing in this guide has been run against a real ATM, SQL Server or Windows host (see the known-gaps list in the production checklist).

## 1. What the platform does and does not do

It runs a fixed **allow-list** of diagnostic and service-management commands on ATM terminals. It never performs customer financial functions: cash dispense or retract, card handling, PIN/EPP access, or transactions. The block is technical: the catalogue only contains allowed commands, a prohibition guard rejects anything that looks financial, and the agent checks again before running. No setting, role or emergency override can lift it.

## 2. Risk levels and approval

| Level | Examples | Approval |
|---|---|---|
| 1 | Health snapshot, log collection, evidence bundle | None |
| 2 | Restart a managed service or application | 1 Supervisor |
| 3 | Higher-impact service actions | 2 different Supervisors |

The requester can never approve their own command. Approvals expire after 30 minutes. A signed command envelope is valid for 10 minutes. Roles: Viewer/Auditor read, Operator requests, Supervisor approves, Administrator configures.

## 3. Turning it on (staged)

1. Apply `db/18`, `db/19`, `db/20` (see `deploy/remote-operations/README.md`).
2. Create the signing certificate and the audit key file (security hardening guide, sections 2 and 3).
3. Set `RemoteOperations:Enabled=true` in the API with `EnabledCommandTypes` containing only read-only Level 1 types first.
4. Enable the agent on one lab terminal (`RemoteOperations:Agent:Enabled=true`, `TrustedKeys` filled in).
5. Run a health snapshot and an evidence bundle. Check the audit chain (`GET /api/v1/operations/audit/verify`).
6. Add Level 2 types, a `ServiceMap`, and a pilot site. Leave self-healing and integrations for last.

## 4. Configuration reference

Section `RemoteOperations` (API): `Enabled`, `EnabledCommandTypes`, `Level2Approvals` (1), `Level3Approvals` (2), `ApprovalValidity` (30 min), `QueueTimeToLive` (1 h), `EnvelopeValidity` (10 min), `LeaseDuration` (60 s), `MaxDeliveryAttempts` (5), `MaxOpenCommandsPerAtm` (5), `EmergencyOverrideEnabled` (false), `RespectChangeFreeze` (true), `EvidenceDirectory`, `MaxBundleMegabytes`, `RequireSignedBundles`, `EvidenceRetentionDays` (90), `MaxBundlesPerAtm`, `MaxEvidenceTotalGigabytes`, `SigningCertificateThumbprint`, `AuditKeyFile`.

Section `RemoteOperations:Agent` (terminal): `Enabled`, `PollInterval`, `TrustedKeys`, `LogSources`, `NetworkTargets`, `EvidenceEncryptionPublicKey`, plus `Services:ServiceMap`, `Apps:Applications`, `SelfHealing`, `VynamicView`. Section `RemoteOperations:Integrations`: connectors and secret names. Examples are in `deploy/remote-operations/`.

Service and application names in commands are **logical** names (`Atm360Agent`, `XfsManager`, ...). The agent maps them to Windows service names. The map is empty by default, so nothing can be restarted until you fill it.

## 5. Day-to-day administration

- **Enable or disable a command type:** edit `EnabledCommandTypes`, restart the API. Removing a type stops new requests; queued commands of that type are rejected at lease time.
- **Rotate the signing key:** security hardening guide section 2.
- **Verify the audit trail:** `GET /api/v1/operations/audit/verify` (Administrator or Auditor) or `ops.usp_VerifyCommandAuditLinks`. A break means someone altered history or the key file changed. Treat it as a security incident.
- **Change freeze:** with `RespectChangeFreeze=true`, Level 2 and 3 commands are held during a freeze. There is no freeze table yet; the freeze comes from the existing site policy. Check the behaviour in your lab before relying on it.
- **Self-healing policy:** per-site `AllowedAutoActions` (empty by default). Level 3 never runs automatically. Kill switch: set `SelfHealing:Enabled=false` or create the kill-switch file on the terminal.
- **Integrations:** see `docs/architecture/PHASE-17-INTEGRATIONS.md`. HTTPS only, host allow-list, secrets by name.
