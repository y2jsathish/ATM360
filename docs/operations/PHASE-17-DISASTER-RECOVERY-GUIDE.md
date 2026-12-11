# Remote operations: disaster recovery guide

Untested procedure. Rehearse it in a lab before you rely on it.

## What must be backed up

| Item | Why | Notes |
|---|---|---|
| SQL database (`ops` schema included) | Commands, approvals, audit chain, public keys | Normal full + log backups |
| **Audit key file** (`AuditKeyFile`) | Without it the audit chain cannot be verified | Store separately from the database backup |
| **Signing certificate** with private key | Needed to sign new commands | If lost, create a new one and follow the rotation steps |
| `EvidenceDirectory` | Signed evidence bundles | File backup; bundles are also recorded in the database |
| API and agent configuration | Rebuild | Keep in source control without secrets |
| Integration secrets | Connectors | Re-issue if lost |

## Restore order

1. Restore SQL Server and the database. Run `deploy/sql/Verify-Deployment.sql`.
2. Restore the audit key file and signing certificate on the API host.
3. Restore `EvidenceDirectory`.
4. Start the API with `RemoteOperations:Enabled=false`. Call the audit verify endpoint. It must report no break.
5. Review commands that were Executing or Accepted at the time of failure: they may have run on a terminal. Mark them Failed or TimedOut after checking the terminal journal. Do not resubmit blindly.
6. Enable the platform and run a Level 1 health snapshot on a lab terminal.

## Failure cases

- **API down:** terminals keep working; the agent retries its poll. Queued commands expire after 1 hour.
- **Database down:** same. Agent replay ids are in memory only, so after an agent restart a command could be re-delivered; the envelope expiry and the command state bound this, but it has not been tested.
- **Integration targets down:** queues retry with back-off; dead letters are in memory and are lost on restart. The audit trail remains the source of truth.
- **Lost signing key:** disable, rotate, re-sign pending commands by resubmitting them.
- **Lost audit key:** history stays in the database but cannot be verified. Start a new chain by recording the break in the incident record and issue a new key file.
