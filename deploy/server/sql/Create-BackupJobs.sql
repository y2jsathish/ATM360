/*==============================================================================
 ATM360 | Phase 19 | Create-BackupJobs.sql
 SQL Server Agent jobs for the ATM360 backup strategy. Idempotent (a job is dropped and re-created). Run as sysadmin.
 Variables: DatabaseName, BackupDirectory (a path on the SQL Server, with trailing backslash, on a different disk or share from the data files), RetentionDays.
   Full      daily 01:30        COPY_ONLY = no: this is the base of the differential chain
   Differential every 6 hours   (not at 01:30)
   Log       every 15 minutes   => data loss window (RPO) of about 15 minutes if the log chain is intact
   Cleanup   daily 04:00        removes backup files older than RetentionDays
 Each backup uses CHECKSUM and COMPRESSION and is followed by RESTORE VERIFYONLY. A passing VERIFYONLY is NOT a restore test: run Test-Restore.ps1 on a schedule.
 In an availability group each job first checks that this replica is the primary (sys.fn_hadr_is_primary_replica) and does nothing otherwise.
 Not executed against SQL Server from the build environment that wrote it. Times are the SQL Server's local time.
==============================================================================*/
:on error exit
SET NOCOUNT ON;
USE msdb;
GO
DECLARE @db sysname = N'$(DatabaseName)', @dir nvarchar(260) = N'$(BackupDirectory)', @ret int = $(RetentionDays);

DECLARE @jobs TABLE (Name sysname, Cmd nvarchar(max), FreqType int, FreqInterval int, SubType int, SubInterval int, StartTime int);
DECLARE @guard nvarchar(400) = N'IF ISNULL(sys.fn_hadr_is_primary_replica(N''' + @db + N'''), 1) = 0 BEGIN PRINT N''Not the primary replica; nothing to do.''; RETURN; END; ';
INSERT @jobs VALUES
 (N'ATM360 - Backup full', @guard + N'DECLARE @f nvarchar(400) = N''' + @dir + @db + N'_FULL_'' + FORMAT(SYSUTCDATETIME(), ''yyyyMMdd_HHmmss'') + N''.bak''; BACKUP DATABASE [' + @db + N'] TO DISK = @f WITH CHECKSUM, COMPRESSION, INIT, STATS = 10; RESTORE VERIFYONLY FROM DISK = @f WITH CHECKSUM;', 4, 1, 1, 0, 13000),
 (N'ATM360 - Backup differential', @guard + N'DECLARE @f nvarchar(400) = N''' + @dir + @db + N'_DIFF_'' + FORMAT(SYSUTCDATETIME(), ''yyyyMMdd_HHmmss'') + N''.bak''; BACKUP DATABASE [' + @db + N'] TO DISK = @f WITH DIFFERENTIAL, CHECKSUM, COMPRESSION, INIT; RESTORE VERIFYONLY FROM DISK = @f WITH CHECKSUM;', 4, 1, 8, 6, 70000),
 (N'ATM360 - Backup log', @guard + N'DECLARE @f nvarchar(400) = N''' + @dir + @db + N'_LOG_'' + FORMAT(SYSUTCDATETIME(), ''yyyyMMdd_HHmmss'') + N''.trn''; BACKUP LOG [' + @db + N'] TO DISK = @f WITH CHECKSUM, COMPRESSION, INIT;', 4, 1, 4, 15, 0),
 (N'ATM360 - Backup cleanup', N'DECLARE @cut datetime = DATEADD(DAY, -' + CAST(@ret AS nvarchar(10)) + N', GETDATE()); EXEC master.dbo.xp_delete_file 0, N''' + @dir + N''', N''bak'', @cut; EXEC master.dbo.xp_delete_file 0, N''' + @dir + N''', N''trn'', @cut;', 4, 1, 1, 0, 40000);

DECLARE @n sysname, @c nvarchar(max), @ft int, @fi int, @st int, @si int, @t int;
DECLARE cur CURSOR LOCAL FAST_FORWARD FOR SELECT Name, Cmd, FreqType, FreqInterval, SubType, SubInterval, StartTime FROM @jobs;
OPEN cur; FETCH NEXT FROM cur INTO @n, @c, @ft, @fi, @st, @si, @t;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF EXISTS (SELECT 1 FROM dbo.sysjobs WHERE name = @n) EXEC dbo.sp_delete_job @job_name = @n;
    EXEC dbo.sp_add_job @job_name = @n, @enabled = 1, @description = N'ATM360 backup strategy (Phase 19)';
    EXEC dbo.sp_add_jobstep @job_name = @n, @step_name = N'Run', @subsystem = N'TSQL', @command = @c, @database_name = N'master', @on_fail_action = 2;
    EXEC dbo.sp_add_jobschedule @job_name = @n, @name = N'Schedule', @freq_type = @ft, @freq_interval = @fi, @freq_subday_type = @st, @freq_subday_interval = @si, @active_start_time = @t;
    EXEC dbo.sp_add_jobserver @job_name = @n;
    PRINT N'Created job: ' + @n;
    FETCH NEXT FROM cur INTO @n, @c, @ft, @fi, @st, @si, @t;
END
CLOSE cur; DEALLOCATE cur;
GO
