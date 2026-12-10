# Phase 17: threat model, risk matrix and penetration test checklist

Scope: the remote operations control plane in `docs/architecture/PHASE-17-REMOTE-OPERATIONS.md`. Status: design review document for pull request 1. None of the controls below have been tested against a real deployment; the unit tests prove the logic, not the network, the certificate authority or the ATM.

## 1. Assets

Integrity of what an ATM runs; availability of ATMs; the command audit trail; signing keys; agent certificates; operator identity; evidence collected from ATMs (may contain logs with sensitive data).

## 2. Threats and controls

| # | Threat (STRIDE) | Example | Control | Residual |
|---|---|---|---|---|
| T1 | Spoofing an operator | Stolen JWT used to restart ATMs | Short-lived JWT from the bank's identity provider, role and scope claims, Level 2 and 3 need a second person, audit | Stolen token plus a colluding approver |
| T2 | Spoofing an agent | A rogue host polls for another ATM's commands | mTLS; terminal id from certificate subject; gateway checks the command belongs to that terminal; certificate policy | Stolen agent private key for that one ATM |
| T3 | Tampering with a command in transit or in the database | Changing `service=Atm360Agent` to another service, or the type to a prohibited one | ECDSA signature over all fields; agent verifies; guard and catalogue repeated at signing and on the agent | Compromised gateway key (see T6) |
| T4 | Replay | Resending an old restart | Command id remembered by the agent, 10-minute expiry, lease | Agent restart forgets ids; expiry still applies. Persisting the id list is a later item |
| T5 | Repudiation | An operator denies a restart | Hash-chained audit with actor, source IP, correlation id, approvers | Operator account sharing |
| T6 | Signing key theft | Attacker signs arbitrary commands | Key kept in certificate store or HSM, not in the database; agents refuse anything outside the allow-list and guard even if validly signed; rotation by key id | Allowed commands (restarts, collection) can still be abused until the key is rotated |
| T7 | Information disclosure | Evidence bundle holds sensitive data | Collection is allow-listed by source; journal files excluded (PR 2); bundles signed and retention-limited (PR 2) | Vendor logs that contain data unexpectedly |
| T8 | Denial of service | Mass restart of an estate | Per-ATM limit, role limits, approvals for restarts, rate limiting in the API; fleet-wide limits to be added with the dashboard | A Supervisor pair acting maliciously |
| T9 | Elevation of privilege | Operator approves own command; one person approves twice | Both refused and audited; approval floor in options, database constraint and agent | Two colluding Supervisors |
| T10 | Financial or customer function misuse | Using the agent to dispense cash or eject a card | Allow-list, declared parameters, prohibition guard at five points, nothing overrides it, handlers cannot be registered for such types | A malicious handler added to the code base: needs code review and signed builds |
| T11 | Audit tampering | DBA edits history | HMAC chain with key outside the database; no UPDATE or DELETE granted; link check in `99_Validate.sql`; application-side verification | An attacker with both the database and the HMAC key |
| T12 | Emergency override abuse | Administrator bypasses approvals | Off by default; Administrator only; not the requester; written reason; audited; never lifts the guard | Administrator acting alone in a real emergency, which is the point of the feature; review afterwards |

## 3. Risk matrix

Likelihood and impact from 1 (low) to 5 (high), before and after the controls above. These are the author's estimates for review, not measurements.

| Threat | L | I | Score before | Score after |
|---|---|---|---|---|
| T10 financial function misuse | 3 | 5 | 15 | 4 |
| T6 signing key theft | 2 | 5 | 10 | 6 |
| T1 operator impersonation | 3 | 4 | 12 | 6 |
| T9 privilege abuse | 2 | 4 | 8 | 4 |
| T2 agent spoofing | 2 | 4 | 8 | 4 |
| T8 mass disruption | 2 | 5 | 10 | 6 |
| T11 audit tampering | 2 | 4 | 8 | 4 |
| T3 tampering | 3 | 4 | 12 | 3 |
| T4 replay | 3 | 3 | 9 | 3 |
| T7 data disclosure | 3 | 3 | 9 | 5 |
| T5 repudiation | 3 | 3 | 9 | 3 |
| T12 override abuse | 2 | 4 | 8 | 4 |

## 4. Penetration test checklist

Run with written authorisation, against a non-production estate first.

- [ ] Submit each prohibited name (cash dispense, retract, card eject, PIN, EPP key load, balance, transfer, transaction, host financial), with case, separator, full-width and zero-width variants, as type and as parameter value. Expect `Prohibited` and an audit row each time; nothing stored.
- [ ] Submit unknown types (`powershell.run`, `registry.edit`, `files.delete`, path traversal in a parameter). Expect refusal.
- [ ] As the highest role, try to release a prohibited command with approval and with the emergency override. Expect refusal.
- [ ] Edit a stored command row in the database to a different type, then let the agent poll. Expect failure at signing and an audit row.
- [ ] Hand an agent a correctly signed prohibited envelope (lab key). Expect rejection by the agent.
- [ ] Alter one byte of a signed envelope; use another terminal's envelope; use an expired one; use an unknown key id. Expect rejection.
- [ ] Replay the same envelope twice. Expect one run.
- [ ] Approve your own command; approve twice; approve as Operator; approve out of scope. Expect refusal.
- [ ] Wait out the approval window and expect delivery to stop.
- [ ] Present a client certificate for ATM A and ask for ATM B's commands. Expect refusal.
- [ ] Expired, revoked, weak-key and wrong-subject certificates. Expect refusal.
- [ ] Edit, delete and insert audit rows as a DBA. Expect `usp_VerifyCommandAuditLinks` or the application check to fail.
- [ ] Try direct INSERT, UPDATE and DELETE on `ops.CommandAudit` and DELETE on `ops.Command` with every application role. Expect permission denied.
- [ ] Flood submissions for one ATM and for one user. Expect the open-command limit and rate limit.
- [ ] Rotate the signing key with the overlap, then retire the old key. Expect old envelopes refused.
- [ ] Confirm the platform is off in a fresh install: nothing enabled, nothing delivered.
