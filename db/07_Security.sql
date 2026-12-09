/*==============================================================================
 ATM360 | Phase 3 | 07_Security.sql
 Roles and least-privilege grants. No logins/users are created here (they depend
 on the bank's domain); see the design document, section 8.1, for the exact
 CREATE USER ... FROM WINDOWS / ALTER ROLE ... ADD MEMBER statements for the gMSAs.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
CREATE ROLE atm360_ingest;      -- ingestion nodes (agent hub)
CREATE ROLE atm360_worker;      -- central worker: monitoring, alert engine, retention
CREATE ROLE atm360_api;         -- REST API / dashboard hub (read mostly, alert acknowledgement)
CREATE ROLE atm360_auditor;     -- read-only audit access
CREATE ROLE atm360_dba_ops;     -- maintenance procedures only
GO
/* ingestion */
GRANT SELECT ON SCHEMA::ref TO atm360_ingest, atm360_worker, atm360_api;
GRANT SELECT ON core.ATM TO atm360_ingest;
GRANT SELECT ON core.ATMDevice TO atm360_ingest;
GRANT SELECT ON core.ATMVendor TO atm360_ingest;
GRANT SELECT, INSERT, UPDATE ON core.DeviceStatus TO atm360_ingest;
GRANT SELECT, INSERT, UPDATE ON core.CashCassette TO atm360_ingest;
GRANT INSERT ON core.CashLevelHistory TO atm360_ingest;
GRANT UPDATE ON core.ATM TO atm360_ingest;                         -- derived status, versions
GRANT INSERT ON evt.HardwareEvents TO atm360_ingest;
GRANT INSERT ON evt.QuarantinedEvents TO atm360_ingest;
GRANT EXECUTE ON core.usp_UpsertHeartbeat TO atm360_ingest;
GRANT EXECUTE ON aud.usp_AppendAuditLog TO atm360_ingest, atm360_worker, atm360_api;
/* worker */
GRANT SELECT, INSERT, UPDATE ON SCHEMA::alr TO atm360_worker;
GRANT SELECT, INSERT, UPDATE ON core.ATMHealth TO atm360_worker;
GRANT INSERT ON core.ATMHealthHistory TO atm360_worker;
GRANT SELECT, UPDATE ON core.ATM TO atm360_worker;
GRANT SELECT ON SCHEMA::core TO atm360_worker;
GRANT SELECT ON evt.HardwareEvents TO atm360_worker;
GRANT SELECT ON SCHEMA::cfg TO atm360_worker;
GRANT EXECUTE ON core.usp_GetSilentAtms TO atm360_worker;
GRANT EXECUTE ON core.usp_ApplyRetention TO atm360_worker;
GRANT EXECUTE ON core.usp_EnsurePartitions TO atm360_worker;
GRANT EXECUTE ON core.usp_CompressColdEventPartitions TO atm360_worker;
/* API */
GRANT SELECT ON SCHEMA::core TO atm360_api;
GRANT SELECT ON SCHEMA::alr  TO atm360_api;
GRANT SELECT ON evt.HardwareEvents TO atm360_api;
GRANT SELECT ON SCHEMA::cfg TO atm360_api;
GRANT UPDATE ON alr.Alerts TO atm360_api;                          -- acknowledge / suppress
GRANT INSERT ON alr.AlertHistory TO atm360_api;
/* auditors */
GRANT SELECT ON SCHEMA::aud TO atm360_auditor;
GRANT EXECUTE ON aud.usp_VerifyAuditChain TO atm360_auditor;
/* maintenance operators */
GRANT EXECUTE ON core.usp_EnsurePartitions TO atm360_dba_ops;
GRANT EXECUTE ON core.usp_ApplyRetention TO atm360_dba_ops;
GRANT EXECUTE ON core.usp_CompressColdEventPartitions TO atm360_dba_ops;
GRANT EXECUTE ON aud.usp_VerifyAuditChain TO atm360_dba_ops;
GO
/* The audit log is append-only through aud.usp_AppendAuditLog. Nobody (including the
   application roles) can touch the table or the chain head directly. */
DENY INSERT, UPDATE, DELETE, ALTER ON aud.AuditLog TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY INSERT, UPDATE, DELETE ON aud.AuditChainHead TO atm360_ingest, atm360_worker, atm360_api, atm360_auditor, atm360_dba_ops;
DENY SELECT ON aud.AuditChainHead TO atm360_ingest, atm360_worker, atm360_api;
/* Events are immutable for the application */
DENY UPDATE, DELETE ON evt.HardwareEvents TO atm360_ingest, atm360_worker, atm360_api;
GO
