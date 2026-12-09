/*==============================================================================
 ATM360 | Phase 3 | 09_Agent_Jobs.sql
 SQL Server Agent jobs for partition maintenance, retention, compression and
 audit-chain verification. Schedules use the SQL Server's local time. In an
 Availability Group, create the jobs on every replica and have each step first
 check sys.fn_hadr_is_primary_replica (or use the worker service's leader lease
 to call the same procedures instead of Agent).
 Backups, CHECKDB and index/statistics maintenance are NOT scheduled here: use the
 bank's standard backup tooling (see design document, section 7).
==============================================================================*/
:on error exit
USE [msdb];
GO
DECLARE @db SYSNAME = N'$(DatabaseName)';
DECLARE @jobs TABLE (JobName SYSNAME, Cmd NVARCHAR(MAX), FreqType INT, FreqInterval INT, StartTime INT);
INSERT @jobs VALUES
 (N'ATM360 - Ensure partitions',      N'EXEC core.usp_EnsurePartitions;',                              4, 1, 1000),
 (N'ATM360 - Apply retention',        N'EXEC core.usp_ApplyRetention;',                                4, 1, 20000),
 (N'ATM360 - Compress cold events',   N'EXEC core.usp_CompressColdEventPartitions @OlderThanDays = 7;', 4, 1, 40000),
 (N'ATM360 - Verify audit chain',
  N'DECLARE @r TABLE (AuditId BIGINT, OccurredUtc DATETIME2(3), Problem VARCHAR(30)); INSERT @r EXEC aud.usp_VerifyAuditChain; IF EXISTS (SELECT 1 FROM @r) THROW 50030, N''Audit chain verification failed.'', 1;',
  8, 1, 50000);

DECLARE @name SYSNAME, @cmd NVARCHAR(MAX), @ft INT, @fi INT, @st INT;
DECLARE c CURSOR LOCAL FAST_FORWARD FOR SELECT JobName, Cmd, FreqType, FreqInterval, StartTime FROM @jobs;
OPEN c; FETCH NEXT FROM c INTO @name, @cmd, @ft, @fi, @st;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF EXISTS (SELECT 1 FROM msdb.dbo.sysjobs WHERE name = @name)
        EXEC msdb.dbo.sp_delete_job @job_name = @name, @delete_unused_schedule = 1;
    EXEC msdb.dbo.sp_add_job @job_name = @name, @enabled = 1, @description = N'ATM360 maintenance (Phase 3).';
    EXEC msdb.dbo.sp_add_jobstep @job_name = @name, @step_name = N'Run', @subsystem = N'TSQL',
         @database_name = @db, @command = @cmd, @on_success_action = 1, @on_fail_action = 2,
         @retry_attempts = 1, @retry_interval = 5;
    EXEC msdb.dbo.sp_add_jobschedule @job_name = @name, @name = N'Schedule', @enabled = 1,
         @freq_type = @ft, @freq_interval = @fi, @freq_recurrence_factor = 1, @active_start_time = @st;
    EXEC msdb.dbo.sp_add_jobserver @job_name = @name, @server_name = N'(local)';
    FETCH NEXT FROM c INTO @name, @cmd, @ft, @fi, @st;
END;
CLOSE c; DEALLOCATE c;
GO
