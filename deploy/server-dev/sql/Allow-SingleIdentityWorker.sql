/*==============================================================================
 ATM360 | DEV server package | Allow-SingleIdentityWorker.sql
 The user site runs the API and the alert/health/status workers in ONE process with ONE Windows identity (NT SERVICE\ATM360-UserSite),
 so that identity is a member of both atm360_api and atm360_worker. db/11_Alerting.sql DENYs the API role read access to
 alr.NotificationChannels, alr.NotificationOutbox and alr.EscalationSteps (a webhook URL is sensitive). A DENY beats the worker's GRANT,
 so the alert engine cannot start and /health/ready answers 503 ("The SELECT permission was denied on the object 'NotificationChannels'").
 This script lifts those three DENYs for the DEV install only. In production give the worker its own login (Deploy-Database.ps1 -WorkerLogin
 different from -UserSiteLogin), which keeps the DENYs. Idempotent. Variables: DatabaseName
==============================================================================*/
:on error exit
SET NOCOUNT ON;
GO
USE [$(DatabaseName)];
GO
REVOKE SELECT ON alr.NotificationChannels FROM atm360_api;
REVOKE SELECT ON alr.NotificationOutbox   FROM atm360_api;
REVOKE SELECT ON alr.EscalationSteps      FROM atm360_api;
PRINT 'DENY SELECT on the notification tables lifted for atm360_api (DEV, single Windows identity for the user site and the worker).';
GO
