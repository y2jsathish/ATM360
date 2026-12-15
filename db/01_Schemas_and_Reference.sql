/*==============================================================================
 ATM360 | Phase 3 | 01_Schemas_and_Reference.sql
 Creates schemas and the reference (enumeration) tables.
 Values mirror the Phase 2 enumerations exactly. Numeric values are a contract
 with the application: NEVER renumber; only append.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
CREATE SCHEMA ref  AUTHORIZATION dbo;   -- enumeration lookups
GO
CREATE SCHEMA core AUTHORIZATION dbo;   -- ATM, devices, cash, current state, health, heartbeat
GO
CREATE SCHEMA evt  AUTHORIZATION dbo;   -- hardware events (high volume, partitioned)
GO
CREATE SCHEMA alr  AUTHORIZATION dbo;   -- alerts and alert history
GO
CREATE SCHEMA cfg  AUTHORIZATION dbo;   -- configuration
GO
CREATE SCHEMA aud  AUTHORIZATION dbo;   -- audit log (tamper-evident)
GO

/* ---- reference tables: identical shape (Value, Name) ---- */
CREATE TABLE ref.VendorType        (Value TINYINT NOT NULL CONSTRAINT PK_ref_VendorType        PRIMARY KEY, Name VARCHAR(40) NOT NULL CONSTRAINT UQ_ref_VendorType_Name        UNIQUE);
CREATE TABLE ref.DeviceState       (Value TINYINT NOT NULL CONSTRAINT PK_ref_DeviceState       PRIMARY KEY, Name VARCHAR(40) NOT NULL CONSTRAINT UQ_ref_DeviceState_Name       UNIQUE);
CREATE TABLE ref.AlarmState        (Value TINYINT NOT NULL CONSTRAINT PK_ref_AlarmState        PRIMARY KEY, Name VARCHAR(40) NOT NULL CONSTRAINT UQ_ref_AlarmState_Name        UNIQUE);
CREATE TABLE ref.CashState         (Value TINYINT NOT NULL CONSTRAINT PK_ref_CashState         PRIMARY KEY, Name VARCHAR(40) NOT NULL CONSTRAINT UQ_ref_CashState_Name         UNIQUE);
CREATE TABLE ref.HealthState       (Value TINYINT NOT NULL CONSTRAINT PK_ref_HealthState       PRIMARY KEY, Name VARCHAR(40) NOT NULL CONSTRAINT UQ_ref_HealthState_Name       UNIQUE);
CREATE TABLE ref.ConnectivityState (Value TINYINT NOT NULL CONSTRAINT PK_ref_ConnectivityState PRIMARY KEY, Name VARCHAR(40) NOT NULL CONSTRAINT UQ_ref_ConnectivityState_Name UNIQUE);
CREATE TABLE ref.OperationalState  (Value TINYINT NOT NULL CONSTRAINT PK_ref_OperationalState  PRIMARY KEY, Name VARCHAR(40) NOT NULL CONSTRAINT UQ_ref_OperationalState_Name  UNIQUE);
CREATE TABLE ref.DeviceClass       (Value TINYINT NOT NULL CONSTRAINT PK_ref_DeviceClass       PRIMARY KEY, Name VARCHAR(40) NOT NULL CONSTRAINT UQ_ref_DeviceClass_Name       UNIQUE);
CREATE TABLE ref.SeverityLevel     (Value TINYINT NOT NULL CONSTRAINT PK_ref_SeverityLevel     PRIMARY KEY, Name VARCHAR(40) NOT NULL CONSTRAINT UQ_ref_SeverityLevel_Name     UNIQUE);
CREATE TABLE ref.AlertState        (Value TINYINT NOT NULL CONSTRAINT PK_ref_AlertState        PRIMARY KEY, Name VARCHAR(40) NOT NULL CONSTRAINT UQ_ref_AlertState_Name        UNIQUE);
CREATE TABLE ref.AlertAction       (Value TINYINT NOT NULL CONSTRAINT PK_ref_AlertAction       PRIMARY KEY, Name VARCHAR(40) NOT NULL CONSTRAINT UQ_ref_AlertAction_Name       UNIQUE);
CREATE TABLE ref.EventClass        (Value TINYINT NOT NULL CONSTRAINT PK_ref_EventClass        PRIMARY KEY, Name VARCHAR(40) NOT NULL CONSTRAINT UQ_ref_EventClass_Name        UNIQUE);
CREATE TABLE ref.CassetteType      (Value TINYINT NOT NULL CONSTRAINT PK_ref_CassetteType      PRIMARY KEY, Name VARCHAR(40) NOT NULL CONSTRAINT UQ_ref_CassetteType_Name      UNIQUE);
CREATE TABLE ref.SiteCriticality   (Value TINYINT NOT NULL CONSTRAINT PK_ref_SiteCriticality   PRIMARY KEY, Name VARCHAR(40) NOT NULL CONSTRAINT UQ_ref_SiteCriticality_Name   UNIQUE);
GO

INSERT ref.VendorType (Value, Name) VALUES
 (0,'Unknown'),(1,'DieboldNixdorf'),(2,'NCR'),(3,'Hyosung'),(4,'GRG'),(5,'OKI'),(6,'GenericXfs');
INSERT ref.DeviceState (Value, Name) VALUES
 (0,'Unknown'),(1,'Online'),(2,'Offline'),(3,'PoweredOff'),(4,'NoDevice'),(5,'HardwareError'),
 (6,'UserError'),(7,'Busy'),(8,'FraudAttempt'),(9,'PotentialFraud');
INSERT ref.AlarmState (Value, Name) VALUES
 (0,'Unknown'),(1,'Clear'),(2,'Raised'),(3,'Acknowledged'),(4,'Latched');
INSERT ref.CashState (Value, Name) VALUES
 (0,'Unknown'),(1,'Ok'),(2,'Low'),(3,'Empty'),(4,'High'),(5,'Full'),(6,'Inoperative'),
 (7,'Missing'),(8,'NotConfigured'),(9,'Manipulated');
INSERT ref.HealthState (Value, Name) VALUES
 (0,'Unknown'),(1,'Healthy'),(2,'Degraded'),(3,'Critical');
INSERT ref.ConnectivityState (Value, Name) VALUES
 (0,'Unknown'),(1,'Connected'),(2,'Silent'),(3,'Disconnected');
INSERT ref.OperationalState (Value, Name) VALUES
 (0,'Unknown'),(1,'InService'),(2,'Degraded'),(3,'OutOfService'),(4,'Maintenance');
INSERT ref.DeviceClass (Value, Name) VALUES
 (1,'CardReader'),(2,'CashDispenser'),(3,'CashRecycler'),(4,'ReceiptPrinter'),(5,'PINPad'),(6,'SIU'),(7,'Other'),(8,'CashAcceptor');
INSERT ref.SeverityLevel (Value, Name) VALUES
 (1,'Info'),(2,'Warning'),(3,'Minor'),(4,'Major'),(5,'Critical');
INSERT ref.AlertState (Value, Name) VALUES
 (1,'Open'),(2,'Acknowledged'),(3,'Suppressed'),(4,'Resolved'),(5,'Closed');
INSERT ref.AlertAction (Value, Name) VALUES
 (1,'Raised'),(2,'OccurrenceAdded'),(3,'Escalated'),(4,'Acknowledged'),(5,'Suppressed'),
 (6,'Unsuppressed'),(7,'Resolved'),(8,'Closed'),(9,'AutoResolved'),(10,'Reopened');
INSERT ref.EventClass (Value, Name) VALUES
 (0,'Unknown'),(1,'System'),(2,'Service'),(3,'Execute'),(4,'User'),(5,'Agent');
INSERT ref.CassetteType (Value, Name) VALUES
 (0,'Unknown'),(1,'Dispense'),(2,'Recycle'),(3,'Deposit'),(4,'Reject'),(5,'Retract'),(6,'Coin');
INSERT ref.SiteCriticality (Value, Name) VALUES
 (0,'Standard'),(1,'High'),(2,'Critical');
GO
