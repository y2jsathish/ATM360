/*==============================================================================
 ATM360 | Phase 19 | Backup-Database.sql
 Full, checksummed, compressed copy-only backup taken before an upgrade. COPY_ONLY so it does not disturb the regular backup chain.
 Variables: DatabaseName, BackupFile (full path on the SQL Server, for example D:\Backup\ATM360-pre-1.4.0.bak)
 Not executed against SQL Server from the build environment that wrote it.
==============================================================================*/
:on error exit
SET NOCOUNT ON;
BACKUP DATABASE [$(DatabaseName)] TO DISK = N'$(BackupFile)'
    WITH COPY_ONLY, CHECKSUM, COMPRESSION, INIT, STATS = 10, NAME = N'ATM360 pre-upgrade';
RESTORE VERIFYONLY FROM DISK = N'$(BackupFile)' WITH CHECKSUM;
