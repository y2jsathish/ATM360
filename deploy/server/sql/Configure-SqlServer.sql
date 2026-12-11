/*==============================================================================
 ATM360 | Phase 19 | Configure-SqlServer.sql
 Instance and database settings for the production ATM360 server. Idempotent. Run as sysadmin AFTER the database exists (deploy\database).
 Variables: DatabaseName, MaxServerMemoryMB (leave room for the OS: total RAM minus 4 to 8 GB on a dedicated server).
 It changes only settings listed below, prints what it did, and does not touch data. Review each line against your DBA standard first: these are starting
 values, not measurements. Not executed against SQL Server from the build environment that wrote it.
==============================================================================*/
:on error exit
SET NOCOUNT ON;
GO
EXEC sys.sp_configure N'show advanced options', 1; RECONFIGURE;
EXEC sys.sp_configure N'max server memory (MB)', $(MaxServerMemoryMB); RECONFIGURE;
EXEC sys.sp_configure N'backup compression default', 1; RECONFIGURE;
EXEC sys.sp_configure N'optimize for ad hoc workloads', 1; RECONFIGURE;
EXEC sys.sp_configure N'show advanced options', 0; RECONFIGURE;
PRINT N'Instance settings applied: max server memory, backup compression, optimize for ad hoc workloads.';
GO
-- Recovery model: FULL, because the backup strategy relies on log backups (RPO of minutes). SIMPLE would make log backups impossible.
IF (SELECT recovery_model_desc FROM sys.databases WHERE name = N'$(DatabaseName)') <> N'FULL'
    ALTER DATABASE [$(DatabaseName)] SET RECOVERY FULL;
ALTER DATABASE [$(DatabaseName)] SET PAGE_VERIFY CHECKSUM;
ALTER DATABASE [$(DatabaseName)] SET AUTO_CLOSE OFF;
ALTER DATABASE [$(DatabaseName)] SET AUTO_SHRINK OFF;
ALTER DATABASE [$(DatabaseName)] SET TRUSTWORTHY OFF;
ALTER DATABASE [$(DatabaseName)] SET QUERY_STORE = ON (OPERATION_MODE = READ_WRITE, MAX_STORAGE_SIZE_MB = 1024);
PRINT N'Database settings applied: FULL recovery, CHECKSUM, auto close/shrink off, TRUSTWORTHY off, Query Store on.';
GO
-- Report (read-only): what a reviewer should look at next
SELECT d.name, d.recovery_model_desc, d.page_verify_option_desc, d.is_trustworthy_on, d.compatibility_level, d.is_query_store_on
FROM sys.databases d WHERE d.name = N'$(DatabaseName)';
SELECT name, value_in_use FROM sys.configurations WHERE name IN (N'max server memory (MB)', N'backup compression default', N'optimize for ad hoc workloads', N'max degree of parallelism');
IF SERVERPROPERTY('IsHadrEnabled') = 1 PRINT N'Always On is enabled on this instance. SQL Agent jobs from 09_Agent_Jobs.sql and Create-BackupJobs.sql must exist on every replica and act only on the primary; see SERVER-PACKAGE.md section on failover.';
