# Phase 18F: certificate lifecycle management

Part of [Phase 18](PHASE-18-FLEET-MANAGEMENT-PLATFORM.md). Off by default: needs `FleetManagement:Enabled` and `FleetManagement:Certificates:Enabled`. Project: `ATM360.CertificateManagement`. Script: `db/24_Certificates.sql`.

## What it is

A **register of certificates** with the facts needed to catch expiry and policy problems: thumbprint, subject, issuer, serial, validity dates, key algorithm and size, purpose (agent client authentication, server TLS, command signing, other), and which bank, region, vendor and terminal it belongs to. A certificate for a terminal takes its bank, region and vendor from the asset register (18A), so the usual scope rules apply.

## What it is not

- It holds **no private key, key file, password, PFX or PEM**. The model has no field for them and the service refuses a value that looks like key material. Tests check the model and the script.
- It **never issues, installs or removes** a certificate on a terminal or server. The CA issues, and installing is a separate approved operation.
- It **does not read certificates from terminals** and does not hook the API's mTLS validation. Something feeds it: an administrator or an automated job posts certificates from a CA export or a scan (`POST /fleet/certificates`). Recording what the agent mTLS check sees would be useful, but that code is on the authentication path and should be its own reviewed change.
- Revoking a certificate here is a **record for tracking**. The API's configured revocation list is unchanged. `GET /fleet/certificates/revoked-thumbprints` gives the register's list so an operator can compare the two.

## Lifecycle

```mermaid
stateDiagram-v2
  [*] --> Active: recorded
  Active --> Superseded: a newer certificate for the same terminal and purpose is recorded
  Active --> Revoked: administrator, with reason
  Superseded --> Revoked: administrator, with reason
```

Expiry is not a stored state. It is worked out from the dates, together with these checks, in this order: revoked, superseded, not yet valid, expired, subject does not name the terminal (agent certificates; same default pattern as the API), weak key (RSA below 2048, EC below 256, other algorithms), renew soon (inside `RenewalWarningDays`), good.

A certificate with no terminal (server or signing) needs a bank and region and is superseded by a newer one with the same subject, bank, region and purpose.

## Renewals

`Open` then `InProgress` (the CA request is made) or `Cancelled`. A renewal **completes by itself** when the replacement certificate is recorded, and keeps the new thumbprint. A certificate can have only one open renewal (also enforced by a unique index). `GET /fleet/certificates/renewals-due` lists active certificates inside the warning window with no open renewal.

## Endpoints (under `/api/v1/fleet/certificates`)

| Method and path | Role | Purpose |
|---|---|---|
| GET `/` | Viewer | List with filters (bank, region, terminal, purpose, state, expiresBefore), keyset paging by `after` |
| GET `/{id}` | Viewer | One certificate with its health |
| GET `/report` | Supervisor | Counts by time to expiry and by health, plus the soonest to expire |
| GET `/renewals-due` | Supervisor | Suggestion list |
| GET `/revoked-thumbprints` | Supervisor | Register's revoked list (advisory) |
| GET `/renewals` | Supervisor | Renewals, optionally by state |
| POST `/` | Administrator | Record a certificate (public facts) |
| POST `/{id}/revoke` | Administrator | Reason and expected revision |
| POST `/{id}/renewals` | Administrator | Open a renewal |
| POST `/renewals/{id}/move` | Administrator | `InProgress` or `Cancelled` |

The actor is taken from the token. A row outside the caller's bank, region or vendor scope is reported as not found.

## Data

`fleet.Certificate` (unique thumbprint, revision for optimistic concurrency, `CertId` as paging cursor) and `fleet.CertificateRenewal`. No row is ever deleted (DENY DELETE). Observing a known thumbprint again changes only its last-seen time.

## Not verified

Nothing here has been compiled or run: the build environment has no .NET SDK, SQL Server or real certificates. Known gaps: no automated test of the SQL store; the report reads at most 50,000 rows; there is no feed yet, so the register stays empty until one is built; certificate chain validation and OCSP/CRL checks are out of scope.
