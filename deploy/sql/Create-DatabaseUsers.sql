/*==============================================================================
 ATM360 | Phase 15 | Create-DatabaseUsers.sql
 Gives the three ATM360 processes a database user each and puts it in exactly
 one ATM360 role. The roles themselves come from db/07_Security.sql; no
 passwords and no secrets are in this file.

   AgentSiteLogin  the agent-facing API site        -> atm360_ingest
   UserSiteLogin   the user-facing API site          -> atm360_api
   WorkerLogin     alert engine and health scoring   -> atm360_worker  (runs inside the user site process)

 Variables (sqlcmd -v):
   DatabaseName   ATM360
   LoginKind      WINDOWS  create the server login FROM WINDOWS (use a gMSA such as CORP\svc-atm360-ingest$, or a domain group)
                  EXISTING the login already exists (a SQL login or a login created by your own process); only the user and role are added
   AgentSiteLogin, UserSiteLogin, WorkerLogin   login names

 Re-runnable. The agent site login must never be shared with the user site or the worker; the script refuses that.
 The worker login may equal the user site login (the user site process runs the alert engine and health scoring and has one Windows identity);
 a separate SQL login for the worker connection is the stricter choice. Both are described in the deployment guide.
==============================================================================*/
:on error exit
SET NOCOUNT ON;
GO
USE [$(DatabaseName)];
GO
DECLARE @kind NVARCHAR(10) = N'$(LoginKind)';
IF @kind NOT IN (N'WINDOWS', N'EXISTING') THROW 50100, 'LoginKind must be WINDOWS or EXISTING.', 1;
IF N'$(AgentSiteLogin)' IN (N'$(UserSiteLogin)', N'$(WorkerLogin)')
    THROW 50101, 'The agent site login must differ from the user site and worker logins: the internet-facing site must not hold alert or worker rights.', 1;
IF N'$(UserSiteLogin)' = N'$(WorkerLogin)'
    PRINT 'NOTE: the user site and the worker use the same login, so that login holds atm360_api and atm360_worker. This is the simple option for a site that uses Windows authentication for both connections; see the deployment guide.';

DECLARE @m TABLE (LoginName SYSNAME NOT NULL, RoleName SYSNAME NOT NULL);
INSERT @m VALUES (N'$(AgentSiteLogin)', N'atm360_ingest'), (N'$(UserSiteLogin)', N'atm360_api'), (N'$(WorkerLogin)', N'atm360_worker');

DECLARE @login SYSNAME, @role SYSNAME, @sql NVARCHAR(MAX);
DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT LoginName, RoleName FROM @m;
OPEN c;
FETCH NEXT FROM c INTO @login, @role;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF SUSER_ID(@login) IS NULL
    BEGIN
        IF @kind = N'EXISTING' THROW 50102, 'A login named in the variables does not exist on this server (LoginKind=EXISTING).', 1;
        SET @sql = N'CREATE LOGIN ' + QUOTENAME(@login) + N' FROM WINDOWS WITH DEFAULT_DATABASE = ' + QUOTENAME(DB_NAME()) + N';';
        EXEC (@sql);
        PRINT 'Created login ' + @login;
    END;
    IF DATABASE_PRINCIPAL_ID(@login) IS NULL
    BEGIN
        SET @sql = N'CREATE USER ' + QUOTENAME(@login) + N' FOR LOGIN ' + QUOTENAME(@login) + N';';
        EXEC (@sql);
    END;
    SET @sql = N'ALTER ROLE ' + QUOTENAME(@role) + N' ADD MEMBER ' + QUOTENAME(@login) + N';';
    EXEC (@sql);
    PRINT 'User ' + @login + ' is a member of ' + @role;
    FETCH NEXT FROM c INTO @login, @role;
END;
CLOSE c;
DEALLOCATE c;

-- separation check: nobody in atm360_ingest may also hold atm360_api or atm360_worker
IF EXISTS (
    SELECT 1 FROM sys.database_role_members i
    JOIN sys.database_principals ri ON ri.principal_id = i.role_principal_id AND ri.name = N'atm360_ingest'
    JOIN sys.database_role_members o ON o.member_principal_id = i.member_principal_id
    JOIN sys.database_principals ro ON ro.principal_id = o.role_principal_id AND ro.name IN (N'atm360_api', N'atm360_worker'))
    THROW 50103, 'A database user is in atm360_ingest and also in atm360_api or atm360_worker. Remove the extra membership.', 1;
GO
