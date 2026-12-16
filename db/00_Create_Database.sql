/*==============================================================================
 ATM360  |  Phase 3  |  00_Create_Database.sql
 Target  : SQL Server 2022 (compatibility level 160), Enterprise or Standard*
           (* table partitioning is available in all editions since SQL 2016 SP1;
              online index rebuilds and some compression features need Enterprise)
 Run mode: sqlcmd / SSMS SQLCMD mode.  Run as a member of sysadmin.
 Purpose : Creates the database, filegroups and database-level options.

 Parameters (supplied with sqlcmd -v, no defaults are assumed):
   DatabaseName  database name (all scripts), e.g. ATM360
   DataPath      folder for data files   (must exist, trailing backslash)
   LogPath       folder for the log file (must exist, trailing backslash)
   Place DataPath on fast storage; put LogPath on a separate volume.
==============================================================================*/
:on error exit

USE [master];
GO
IF DB_ID(N'$(DatabaseName)') IS NOT NULL
    THROW 50001, N'Database already exists. Refusing to continue.', 1;
GO
CREATE DATABASE [$(DatabaseName)]
ON PRIMARY
    (NAME = N'ATM360_primary', FILENAME = N'$(DataPath)ATM360_primary.mdf', SIZE = 256MB, FILEGROWTH = 256MB),
FILEGROUP [FG_CORE]
    (NAME = N'ATM360_core01',  FILENAME = N'$(DataPath)ATM360_core01.ndf',  SIZE = 2GB,   FILEGROWTH = 512MB),
FILEGROUP [FG_EVENTS]
    (NAME = N'ATM360_events01', FILENAME = N'$(DataPath)ATM360_events01.ndf', SIZE = 16GB, FILEGROWTH = 2GB),
    (NAME = N'ATM360_events02', FILENAME = N'$(DataPath)ATM360_events02.ndf', SIZE = 16GB, FILEGROWTH = 2GB),
FILEGROUP [FG_ARCHIVE]
    (NAME = N'ATM360_archive01', FILENAME = N'$(DataPath)ATM360_archive01.ndf', SIZE = 8GB, FILEGROWTH = 2GB)
LOG ON
    (NAME = N'ATM360_log', FILENAME = N'$(LogPath)ATM360_log.ldf', SIZE = 4GB, FILEGROWTH = 1GB)
COLLATE Latin1_General_100_CI_AS;
GO
ALTER DATABASE [$(DatabaseName)] MODIFY FILEGROUP [FG_CORE] DEFAULT;
ALTER DATABASE [$(DatabaseName)] SET COMPATIBILITY_LEVEL = 160;
ALTER DATABASE [$(DatabaseName)] SET RECOVERY FULL;
ALTER DATABASE [$(DatabaseName)] SET PAGE_VERIFY CHECKSUM;
ALTER DATABASE [$(DatabaseName)] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;
ALTER DATABASE [$(DatabaseName)] SET ALLOW_SNAPSHOT_ISOLATION ON;
ALTER DATABASE [$(DatabaseName)] SET AUTO_UPDATE_STATISTICS_ASYNC ON;
-- Accelerated Database Recovery is not available in SQL Server Express (EngineEdition 4); the database works without it.
IF CAST(SERVERPROPERTY('EngineEdition') AS int) <> 4
    ALTER DATABASE [$(DatabaseName)] SET ACCELERATED_DATABASE_RECOVERY = ON;
ALTER DATABASE [$(DatabaseName)] SET QUERY_STORE = ON
    (OPERATION_MODE = READ_WRITE, CLEANUP_POLICY = (STALE_QUERY_THRESHOLD_DAYS = 30),
     DATA_FLUSH_INTERVAL_SECONDS = 900, MAX_STORAGE_SIZE_MB = 2048, QUERY_CAPTURE_MODE = AUTO);
ALTER DATABASE [$(DatabaseName)] SET TARGET_RECOVERY_TIME = 60 SECONDS;
GO
