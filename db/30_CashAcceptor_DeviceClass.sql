-- Phase 15E: adds device class 8 'CashAcceptor' to ref.DeviceClass.
-- Agent 0.3.0 and later can monitor a CIM service on its own (DeviceClass CashAcceptor = 8). Without this row an ATM that registers such a
-- device, or an event or cash report that names it, is refused by the foreign keys to ref.DeviceClass. Additive, idempotent, safe to re-run.
-- Run once per database before registering ATMs that use a CashAcceptor device. 01_Schemas_and_Reference.sql already contains the row for new installs.
SET NOCOUNT ON;
GO
:on error exit
USE [$(DatabaseName)];
GO
IF NOT EXISTS (SELECT 1 FROM ref.DeviceClass WHERE Value = 8)
BEGIN
    INSERT ref.DeviceClass (Value, Name) VALUES (8, 'CashAcceptor');
    PRINT 'ref.DeviceClass: added 8 CashAcceptor.';
END
ELSE
    PRINT 'ref.DeviceClass: 8 already present.';
