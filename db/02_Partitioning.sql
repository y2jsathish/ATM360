/*==============================================================================
 ATM360 | Phase 3 | 02_Partitioning.sql
 Partition functions and schemes.

  pf_MonthlyUtc / ps_MonthlyUtc  RANGE RIGHT on datetime2(3), one partition per
      calendar month (UTC). Used by every time-series table in FG_EVENTS.
      Created with the previous month through +13 months; core.usp_EnsureMonthlyPartitions
      (script 06) keeps it rolling forward.
  pf_YearlyUtc  / ps_YearlyUtc   RANGE RIGHT, one partition per year, FG_ARCHIVE,
      used by the columnstore archive.

 Rows older than the first boundary fall into partition 1; rows newer than the
 last boundary fall into the last partition. The ingestion layer quarantines
 events outside the accepted time window (see cfg.Configuration Ingest.*), so
 neither edge case should hold real data.
==============================================================================*/
:on error exit
USE [$(DatabaseName)];
GO
DECLARE @now   datetime2(3) = SYSUTCDATETIME();
DECLARE @start date = DATEFROMPARTS(YEAR(DATEADD(MONTH, -1, @now)), MONTH(DATEADD(MONTH, -1, @now)), 1);
DECLARE @i int = 0, @list nvarchar(max) = N'';
WHILE @i < 15
BEGIN
    SET @list += CASE WHEN @i = 0 THEN N'' ELSE N',' END
               + N'''' + CONVERT(char(10), DATEADD(MONTH, @i, @start), 23) + N'T00:00:00.000''';
    SET @i += 1;
END;
DECLARE @sql nvarchar(max) =
    N'CREATE PARTITION FUNCTION pf_MonthlyUtc (datetime2(3)) AS RANGE RIGHT FOR VALUES (' + @list + N');';
EXEC sys.sp_executesql @sql;

SET @list = N''; SET @i = 0;
DECLARE @y int = YEAR(@now) - 1;
WHILE @i < 20
BEGIN
    SET @list += CASE WHEN @i = 0 THEN N'' ELSE N',' END
               + N'''' + CAST(@y + @i AS nchar(4)) + N'-01-01T00:00:00.000''';
    SET @i += 1;
END;
SET @sql = N'CREATE PARTITION FUNCTION pf_YearlyUtc (datetime2(3)) AS RANGE RIGHT FOR VALUES (' + @list + N');';
EXEC sys.sp_executesql @sql;
GO
CREATE PARTITION SCHEME ps_MonthlyUtc AS PARTITION pf_MonthlyUtc ALL TO ([FG_EVENTS]);
CREATE PARTITION SCHEME ps_YearlyUtc  AS PARTITION pf_YearlyUtc  ALL TO ([FG_ARCHIVE]);
GO
