# Remote operations production checklist (Phase 17)

**[x]** verified in this repository by a test or file. **[ ]** open: needs a lab, customer system or decision. Nothing marked open has been done.

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | Allow-list catalogue and prohibition guard block financial/customer functions, agent re-checks | RemoteOperations and Agent tests |
| [x] | Defaults off (platform, command types, self-healing, integrations, Vynamic View, emergency override) | Options tests |
| [x] | Audit chain, signing, approvals, expiry covered by unit tests | 112 + later tests |
| [ ] | `db/18`, `db/19`, `db/20` applied to a real SQL Server and `Verify-Deployment.sql` passes | DBA. Never run |
| [ ] | Signing certificate and audit key file created, backed up separately | Security |
| [ ] | Agent mTLS tested with a real terminal and CA | Never exercised |
| [ ] | `ServiceMap` and `Applications` reviewed per terminal image | Per vendor |
| [ ] | SCM recovery and failure-flag settings applied and a self-restart tested | `Set-Atm360AgentRecovery.ps1`, unverified |
| [ ] | One lab terminal per vendor (DN, NCR, Hyosung, GRG, OKI) ran each enabled command | No vendor lab run |
| [ ] | Each integration tested against the real system (Remedy least certain) | Never run |
| [ ] | WPF Operations and Analytics screens run on Windows with a screen reader | Never run |
| [ ] | Restore rehearsal per the disaster recovery guide | Ops |
| [ ] | Penetration test | Security |
| [ ] | Pilot site with Level 1 only, then Level 2 | Business |

## Known gaps
No legal-hold API. No change-freeze table. Integration queues, ticket map and dead letters are in memory. Agent replay ids are in memory. Syslog is unencrypted. The PDF export is plain text. SQL stores and analytics queries never ran against SQL Server. The SignalR push is tested only through the notifier seam.
