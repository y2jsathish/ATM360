# Security notes (DEV server)

| Requirement | How it is met | Evidence |
|---|---|---|
| HTTPS | Both sites listen on HTTPS only (Kestrel endpoint with a LocalMachine\My certificate, `AllowInvalid=false`). Configuration check `TLS-001/002`. | Executed (Linux, PFX certificate). |
| Mutual TLS for agent ingest | Agent site: `ClientCertificateMode=RequireCertificate`, certificate chain validation (`CertificateTypes.Chained`), terminal id = certificate CN, every write checked against the certificate's terminal. | Executed: no certificate refused, certificate from another CA refused, valid certificate 200, valid certificate for another terminal 403 (e2e E01-E04). |
| Certificate validation | Never disabled. `AgentRevocationMode` is `Online` or `Offline` for real PKI; the DEV template uses `NoCheck` only because a throw-away CA has no CRL (Verify warns). The e2e script and probes trust a private CA by building the chain against that one CA, not by ignoring errors. | Config rule AGT-REV; code in `tests\Invoke-DN200VEndToEnd.ps1`. |
| Least-privilege SQL | Agent site = role `atm360_ingest` (execute on ingest procedures only), user site API = `atm360_api`, engines = `atm360_worker`; separate logins; Windows integrated authentication; no password anywhere. No application login has DDL or `db_owner` (Verify-Database.sql). | Executed with three SQL logins on SQL Server 2022; found and fixed a missing grant (`cfg.fn_GetInt` for the worker). |
| Role-based dashboard access | JWT roles Viewer / Operator / Supervisor / Administrator plus region and vendor scope claims; hub group joins are checked against the same scope. | 304 SQL-backed API tests pass (scope, hub and role tests). |
| Audit logging | `ops.CommandAudit` hash chain (HMAC), alert history, `aud` schema, Serilog files per site. | Executed; found and fixed a bug that made every audit row fail verification on SQL Server. |
| Secure configuration | Templates hold placeholders only; the installer refuses secret-like parameters; the DEV signing key reaches the service as a private environment value, never a file; `Build-ServerDevPackage.ps1` fails on any .pfx/.key/password file. | Build step "secret scan". |
| No financial commands | The ingest and cash contracts carry device state, counts and events only. Remote operations stay OFF (`RemoteOperations:Enabled` is not set). CIM storage holds counts and status, never values or card data; forbidden attribute names (PAN, PIN, track, key...) are quarantined on ingest. | Code review + `EventValidator` tests. |
| No direct XFS access from the server | The server has no XFS dependency; only the agent talks to hardware. | By construction. |

DEV-only choices you must not carry to production: the DEV CA, `AgentRevocationMode=NoCheck`, `AuthMode=DevToken` (Development environment, HS256 signing key), `OpenApi` enabled.
