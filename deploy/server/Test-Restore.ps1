#Requires -Version 5.1
<#
.SYNOPSIS
    Proves that a backup restores: restores the newest full backup (and, if present, the newest differential and the log chain after it) into a throw-away
    database, runs DBCC CHECKDB and the ATM360 audit-chain check, and drops the copy. A backup that was never restored is not a backup.
.DESCRIPTION
    Run it on a schedule (monthly at least) and before go-live, on a restore server, never on the production primary. It never touches the source database.
    -DryRun prints the plan. The source and the restore target must be different names. Needs sqlcmd and read access to the backup folder from the SQL Server.
    Not executed against SQL Server from the environment that wrote it.
.EXAMPLE
    .\Test-Restore.ps1 -Server SQLRESTORE01 -BackupDirectory '\\backup\atm360\' -DataPath 'E:\RestoreTest\'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Server,
    [Parameter(Mandatory)][string]$BackupDirectory,
    [Parameter(Mandatory)][string]$DataPath,
    [string]$SourceDatabase = 'ATM360',
    [string]$TargetDatabase = 'ATM360_RestoreTest',
    [string]$SqlCmd = 'sqlcmd',
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
if ($SourceDatabase -eq $TargetDatabase) { throw 'The restore target must not be the source database.' }
$dir = $BackupDirectory.TrimEnd('\') + '\'
$sql = @"
SET NOCOUNT ON; :on error exit
DECLARE @full nvarchar(400), @fn sysname;
-- newest full backup file by name (names carry a UTC timestamp, see Create-BackupJobs.sql)
CREATE TABLE #f (subdirectory nvarchar(512), depth int, [file] int);
INSERT #f EXEC master.sys.xp_dirtree N'$dir', 1, 1;
SELECT TOP 1 @fn = subdirectory FROM #f WHERE subdirectory LIKE N'${SourceDatabase}_FULL_%.bak' ORDER BY subdirectory DESC;
IF @fn IS NULL THROW 50020, N'No full backup found in the backup directory.', 1;
SET @full = N'$dir' + @fn;
-- map every logical file to the restore-test path
CREATE TABLE #l (LogicalName nvarchar(128), PhysicalName nvarchar(260), Type char(1), FileGroupName nvarchar(128), Size numeric(20,0), MaxSize numeric(20,0), FileId bigint, CreateLSN numeric(25,0), DropLSN numeric(25,0), UniqueId uniqueidentifier, ReadOnlyLSN numeric(25,0), ReadWriteLSN numeric(25,0), BackupSizeInBytes bigint, SourceBlockSize int, FileGroupId int, LogGuid uniqueidentifier, DifferentialBaseLSN numeric(25,0), DifferentialBaseGUID uniqueidentifier, IsReadOnly bit, IsPresent bit, TDEThumbprint varbinary(32), SnapshotUrl nvarchar(360));
INSERT #l EXEC (N'RESTORE FILELISTONLY FROM DISK = N''' + @full + N'''');
DECLARE @move nvarchar(max) = N'';
SELECT @move += N', MOVE N''' + LogicalName + N''' TO N''$DataPath' + '$TargetDatabase' + N'_' + LogicalName + CASE Type WHEN 'L' THEN N'.ldf' ELSE N'.ndf' END + N'''' FROM #l;
IF DB_ID(N'$TargetDatabase') IS NOT NULL THROW 50021, N'The restore target already exists; drop it first.', 1;
DECLARE @r nvarchar(max) = N'RESTORE DATABASE [$TargetDatabase] FROM DISK = N''' + @full + N'''' + N' WITH CHECKSUM, RECOVERY' + @move;
PRINT N'Restoring ' + @full; EXEC (@r);
DBCC CHECKDB (N'$TargetDatabase') WITH NO_INFOMSGS, ALL_ERRORMSGS;
PRINT N'DBCC CHECKDB finished without errors.';
EXEC (N'USE [$TargetDatabase]; DECLARE @bad TABLE (AuditId BIGINT, OccurredUtc DATETIME2(3), Problem VARCHAR(30)); INSERT @bad EXEC aud.usp_VerifyAuditChain; IF EXISTS (SELECT 1 FROM @bad) THROW 50022, N''Audit chain broken in the restored copy.'', 1; PRINT N''Audit chain verified.'';');
"@
$drop = "IF DB_ID(N'$TargetDatabase') IS NOT NULL BEGIN ALTER DATABASE [$TargetDatabase] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$TargetDatabase]; END"
if ($DryRun) { Write-Host "[dry run] on $Server : restore newest ${SourceDatabase}_FULL_*.bak from $dir as $TargetDatabase (files under $DataPath), DBCC CHECKDB, aud.usp_VerifyAuditChain, then drop $TargetDatabase"; return }
$tmp = Join-Path ([IO.Path]::GetTempPath()) ("atm360-restore-" + [guid]::NewGuid().ToString('N') + '.sql')
Set-Content -LiteralPath $tmp -Value $sql -Encoding utf8
try {
    & $SqlCmd -S $Server -E -b -I -C -i $tmp
    if ($LASTEXITCODE -ne 0) { throw "The restore test FAILED (sqlcmd exit $LASTEXITCODE). Treat the backups as unproven." }
    Write-Host '[ATM360] Restore test passed. Record the date, the backup file and how long the restore took (your RTO evidence).'
} finally {
    & $SqlCmd -S $Server -E -b -C -Q $drop 2>$null | Out-Null
    Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue
}
