# Phase 17C, 17D, 17I: remote diagnostics, log collection and evidence bundles

Status: pull request 2 of 6. Builds on `PHASE-17-REMOTE-OPERATIONS.md`. Everything here is **read-only collection** (Level 1, no approval) and is off by default.

## 1. What was verified and what was not

| Item | State | How |
|---|---|---|
| Redaction (card numbers by Luhn, passwords, tokens, keys) and the never-collect file rules | Verified | 44 unit tests in `ATM360.Diagnostics.Tests` |
| ZIP bundle, manifest hashes, tamper, zip-bomb and path checks | Verified | Unit tests |
| Package signing (RSA and ECDSA certificates), optional encryption (AES-256-GCM, RSA-OAEP key wrap) | Verified | Unit tests with generated keys |
| Chain of custody and retention selection | Verified | Unit tests |
| JSON, HTML (encoded, no script) and PDF reports | Verified | Unit tests; the PDF structure is checked, it has not been opened in a PDF viewer here |
| The seven handlers, accepted by the handler registry | Verified | Unit tests; none can be registered if it names a prohibited capability |
| REST endpoints, approvals through to completion, scope, evidence upload and download, signature and manifest refusal | Verified | 19 endpoint tests through the real API pipeline with in-memory stores and a real agent executor, handlers and HTTP client |
| `SqlCommandStore`, `SqlAuditSink`, `SqlDeviceDirectory` and `db/18_RemoteOperations.sql` | **Not verified** | No SQL Server here. One SQL test (`SqlCommandStoreTests`) is written and skips without `ATM360_TEST_SQL`; run it, after deploying script 18, before enabling the feature |
| Windows event log reader, installed software, Windows services listing | **Not verified** | Written for Windows and compiled here; never run on Windows |
| Real certificate store, real mTLS, Kestrel with a real client certificate | **Not verified** | Tests inject the certificate, as the existing API tests do |
| Vendor diagnostics (Diebold Nixdorf, NCR, Hyosung, GRG, OKI) | **Not built** | `IVendorDiagnostics` is the hook; a vendor adapter has to supply the read-only files. The bundle says so when none is configured |
| Cash status snapshot content | Partly | Reads the cash unit counts the agent already holds for the cash reporter. Not tested against a real dispenser |

## 2. APIs

Operator side (JWT; roles as elsewhere; ATM scope applies):

| Method and path | Role | Purpose |
|---|---|---|
| `POST /api/v1/operations/logs` | Operator | `{terminalId, source, sinceMinutes?, maxMegabytes?, reason, idempotencyKey}` |
| `POST /api/v1/operations/healthsnapshot` | Operator | `{terminalId, format?, reason, idempotencyKey}`, format `zip`, `json` or `html` |
| `POST /api/v1/operations/networkdiagnostics` | Operator | same shape |
| `POST /api/v1/operations/deviceinventory` | Operator | same shape |
| `POST /api/v1/operations/evidence` | Operator | one-click diagnostic bundle |
| `POST /api/v1/operations/commands` | Operator | any enabled catalogue command (Level 2 and 3 wait for approval) |
| `GET /api/v1/operations/commands`, `/{id}` | Viewer | list and read, filtered by scope |
| `POST /api/v1/operations/commands/{id}/approve`, `/cancel`, `/emergency-override` | Supervisor, Operator, Supervisor (override needs Administrator and is off by default) | |
| `GET /api/v1/operations/bundles`, `/{id}/download` | Supervisor | download writes a custody entry and an audit row |
| `GET /api/v1/operations/catalogue`, `/audit/verify`, `/signing-keys` | Viewer, Supervisor, Supervisor | |

Agent side (client certificate; the terminal comes from the certificate): `POST /api/v1/ingest/commands/next`, `/{id}/accept`, `/start`, `/reject`, `/complete`, and `POST /api/v1/ingest/evidence`.

These endpoints are mapped only when `RemoteOperations:Enabled` is true, so the committed `docs/api/openapi.v1.json` (generated with the feature off) is unchanged by this pull request. Every request answers 403 for a prohibited command, 400 for an unknown one, 409 for a conflict and 429 for the per-ATM limit.

## 3. What is collected and what never is

* **Sources** (the `source` parameter is a choice, never a path): Windows Application and System event logs, ATM360 logs, XFS logs, vendor logs, service logs, network logs. The agent reads only the directories named in its own configuration.
* **Never collected, whatever is configured** (`LogFileGuard`): electronic journals, anything whose name suggests cards, PINs, keys, transactions, receipts, cash, accounts or credentials, certificates and key files, memory dumps. Skipped files are counted in the bundle notes.
* **Redaction** of what remains: Luhn-valid 13 to 19 digit numbers, values after password, secret, token, bearer, PIN, key and similar words, private key blocks. The count is in the manifest. Redaction is a safety net; it does not make it acceptable to point a log source at a folder that holds cardholder data.
* **Not read**: process command lines and environment variables (they often hold secrets), network targets typed by an operator (diagnostics probe only configured targets, so the feature cannot scan a network).

## 4. Bundle, signing, custody, retention

* The ZIP holds the files, `manifest.json` (SHA-256 of every file, sizes, redaction count, notes) and, for evidence, `report.json`, `report.html` and `summary.pdf`.
* The agent signs the bundle hash with its client certificate key (RSA or ECDSA). The server verifies the signature against the certificate that made the connection and refuses an unsigned or invalid bundle (`RequireSignedBundles`, on by default). A plain ZIP must also match its manifest or it is refused.
* Optional encryption (`EvidenceEncryptionPublicKey`): the ZIP is encrypted to an RSA public key held by the evidence team, so a copy of the folder is not readable. The server then cannot check the inside; it records `EncryptedNotChecked`.
* Chain of custody: the agent starts a hash chain (Collected, Signed), the server continues it (Uploaded, Received, Verified, Accessed on every download). Editing or removing an entry breaks the chain. The same events go to the command audit chain.
* Retention: `EvidenceRetentionDays` (90), `MaxBundlesPerAtm` (50), `MaxEvidenceTotalGigabytes` (50), applied hourly; a bundle on legal hold is never deleted, and each deletion is audited. There is no API to set a legal hold yet (the store supports it).
* Storage is a folder on the server (`RemoteOperations:EvidenceDirectory`); limit it to the service account. Bundles can contain sensitive operational data even after redaction.

## 5. Configuration

Server (`appsettings`, all off by default; outside Development the signing certificate and audit key file are required):

```json
"RemoteOperations": {
  "Enabled": true,
  "EnabledCommandTypes": [ "health.snapshot", "logs.collect", "network.diagnostics", "device.inventory", "evidence.collect" ],
  "EvidenceDirectory": "D:\\ATM360\\Evidence",
  "SigningCertificateThumbprint": "<ECDSA P-256 certificate in LocalMachine\\My>",
  "AuditKeyFile": "D:\\ATM360\\secrets\\audit.key",
  "MaxBundleMegabytes": 100,
  "RequireSignedBundles": true
}
```

Agent (needs `Transport` enabled; it reuses the server address, terminal id and client certificate):

```json
"RemoteOperations": { "Agent": {
  "Enabled": true,
  "PollInterval": "00:00:15",
  "TrustedKeys": [ { "Id": "<id from GET /signing-keys>", "Spki": "<base64>" } ],
  "LogSources": { "Atm360": { "Directories": [ "C:\\ProgramData\\ATM360\\logs" ], "Patterns": [ "*.log" ] },
                  "Xfs": { "Directories": [ "C:\\ProgramData\\ATM360\\xfs" ] } },
  "NetworkTargets": [ "atm360.bank.local:443" ],
  "EvidenceEncryptionPublicKey": ""
} }
```

Rotating the command signing key: publish the new public key to agents (add it to `TrustedKeys`), switch the gateway certificate, then remove the old key from agents.

## 6. Known gaps

* The agent remembers executed command ids in memory only, so a restart forgets them. The envelope expires after 10 minutes, which bounds a replay; persisting the list is a later item.
* The PDF is a plain text summary, not a designed document.
* No SignalR push yet; the dashboard polls until pull request 5.
* Listing bundles reads every metadata file (capped at 500 results); fine for thousands of bundles, not for millions.
