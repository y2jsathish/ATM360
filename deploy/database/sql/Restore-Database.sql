/*==============================================================================
 ATM360 | Phase 19 | Restore-Database.sql
 DESTRUCTIVE. Replaces the database with a backup taken by Backup-Database.sql. This is the rollback for a failed upgrade: scripts 11 to 29 only add
 objects and have no "down" scripts, so rolling back means restoring the backup, and everything written since the backup is lost.
 Stop every ATM360 site, worker and agent site first, so nothing writes while this runs.
 Variables: DatabaseName, BackupFile, ConfirmDatabaseName (must equal DatabaseName; a typing check, not a security control)
 Not executed against SQL Server from the build environment that wrote it.
==============================================================================*/
:on error exit
SET NOCOUNT ON;
IF N'$(ConfirmDatabaseName)' <> N'$(DatabaseName)'
    THROW 50010, N'ConfirmDatabaseName does not match DatabaseName. Nothing was restored.', 1;
IF DB_ID(N'$(DatabaseName)') IS NULL
    THROW 50011, N'The database does not exist here. Restore it with the original file paths by hand.', 1;
USE [master];
ALTER DATABASE [$(DatabaseName)] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
RESTORE DATABASE [$(DatabaseName)] FROM DISK = N'$(BackupFile)' WITH REPLACE, CHECKSUM, STATS = 10;
ALTER DATABASE [$(DatabaseName)] SET MULTI_USER;
