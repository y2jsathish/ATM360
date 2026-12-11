# Remote operations: security hardening guide

Read with `docs/architecture/PHASE-17-THREAT-MODEL.md`. None of this has been exercised against real certificates, a real CA or a real ATM.

## 1. Network

- Agents connect **outbound only** to the API over mTLS. Open no inbound port on a terminal.
- Put the agent endpoint on its own site and app pool, separate from the operator API. Require client certificates there and check revocation.
- Operators use JWT from your identity provider with role and region/vendor scope claims. Do not accept operator tokens on the agent endpoint, or the reverse.

## 2. Command signing key

- Commands are ECDSA P-256 signed. The private key lives in the certificate store of the API host (`SigningCertificateThumbprint`), non-exportable if your policy allows. The database keeps only public keys and dates (`ops.SigningKey`).
- **Rotation:** (1) create a new certificate; (2) insert its public key into `ops.SigningKey` with a start date (`atm360_dba_ops` only); (3) add the new public key to `RemoteOperations:Agent:TrustedKeys` on terminals **before** the switch, keeping the old one; (4) switch the thumbprint and restart the API; (5) after the envelope validity and queue time-to-live have passed (about 1 hour), remove the old key from agents and mark it retired.
- If the key may be stolen: disable the platform (section 6), rotate, then review the audit trail.

## 3. Audit key

The audit trail is an HMAC-SHA256 hash chain. The key is read from `AuditKeyFile` outside the database. Give the file to the API service account only (read), back it up separately from the database, and never rotate it without keeping the old file to verify old rows. A database administrator who changes rows cannot recompute valid links without this key. The database login cannot update or delete audit rows (`DENY`, db/18).

## 4. Database permissions

Use the roles created by db/18: `atm360_api`, `atm360_worker`, `atm360_ingest`, `atm360_auditor`, `atm360_dba_ops`. No role can delete commands or approvals, and none can change audit rows directly. Run `deploy/sql/Verify-Deployment.sql` after each upgrade.

## 5. Evidence and logs

Bundles are signed (`RequireSignedBundles=true`). Set `EvidenceEncryptionPublicKey` on agents to add AES-GCM/RSA-OAEP encryption; keep the private key offline. Restrict `EvidenceDirectory` to the API account. Retention defaults to 90 days. Log redaction removes common secrets, but it is pattern-based: review what your vendor logs contain before enabling a log source.

## 6. Emergency disable

Fastest to slowest: (1) set `RemoteOperations:Enabled=false` and recycle the API (no new commands; endpoints are not mapped); (2) on terminals, set `RemoteOperations:Agent:Enabled=false` or push the kill-switch file; (3) revoke the agent certificates. Emergency override (`EmergencyOverrideEnabled`, off by default) can skip waiting for a second approver only for allowed commands; it needs a reason of at least 20 characters, is audited, and never bypasses the prohibition guard.

## 7. Hardening checklist

- [ ] Signing and audit keys created, backed up separately
- [ ] mTLS and revocation tested with a real terminal
- [ ] Only Level 1 types enabled at first
- [ ] `ServiceMap` lists only the services you intend to restart
- [ ] Syslog is unencrypted: use only on a trusted network or prefer HTTPS connectors
- [ ] Penetration test of the operator API and agent endpoint
