/*==============================================================================
 ATM360 | Phase 15 | Register-Atms.sql
 Registers ATMs and their devices from two CSV files. The server does not create
 ATMs by itself: an agent whose terminal is not registered is refused (404), and
 an event for a device the server does not know is quarantined. Run this before
 the agents are switched on.

 Files (UTF-8, header row, comma separated, in the folder CsvDirectory on the SQL Server machine):

   atms.csv     TerminalId,VendorType,Model,Branch,City,Region,Country,Criticality
                VendorType: 1 DieboldNixdorf, 2 NCR, 3 Hyosung, 4 GRG, 5 OKI, 6 GenericXfs
                Country: two letters (may be empty); Criticality: 0 Standard, 1 High, 2 Critical
   devices.csv  TerminalId,DeviceClass,LogicalName
                DeviceClass: 1 CardReader, 2 CashDispenser, 3 CashRecycler, 4 ReceiptPrinter, 5 PinPad, 6 Siu, 7 Other, 8 CashAcceptor (a CIM service monitored on its own)
                LogicalName must equal the agent's Monitoring:Devices:DeviceId for that device (cash units are reported under it)

 Variables (sqlcmd -v): DatabaseName, CsvDirectory (ending in a path separator), DryRun (1 = check and roll back, 0 = commit),
   BulkOptions: , CODEPAGE = ''65001''   on Windows (reads UTF-8, so Arabic and accented names survive); empty on Linux, which does not accept CODEPAGE.
   Single quotes are doubled because the value is spliced into a quoted string. On Windows pass it as an environment variable (spaces break sqlcmd -v).

 All or nothing: if anything is wrong nothing is written and every problem is listed.
 Existing ATMs and devices are left as they are (this registers, it does not update).
 The Region value is what a user's atm360_region claim must match to see the ATM.
==============================================================================*/
:on error exit
SET NOCOUNT ON;
GO
USE [$(DatabaseName)];
GO
DROP TABLE IF EXISTS #atm, #dev, #problem;
CREATE TABLE #atm (TerminalId NVARCHAR(200) COLLATE DATABASE_DEFAULT, VendorType NVARCHAR(10) COLLATE DATABASE_DEFAULT, Model NVARCHAR(200) COLLATE DATABASE_DEFAULT, Branch NVARCHAR(200) COLLATE DATABASE_DEFAULT, City NVARCHAR(200) COLLATE DATABASE_DEFAULT, Region NVARCHAR(200) COLLATE DATABASE_DEFAULT, Country NVARCHAR(10) COLLATE DATABASE_DEFAULT, Criticality NVARCHAR(10) COLLATE DATABASE_DEFAULT);
CREATE TABLE #dev (TerminalId NVARCHAR(200) COLLATE DATABASE_DEFAULT, DeviceClass NVARCHAR(10) COLLATE DATABASE_DEFAULT, LogicalName NVARCHAR(200) COLLATE DATABASE_DEFAULT);
CREATE TABLE #problem (Problem NVARCHAR(400) COLLATE DATABASE_DEFAULT);

DECLARE @sql NVARCHAR(MAX);
SET @sql = N'BULK INSERT #atm FROM ''$(CsvDirectory)atms.csv'' WITH (FORMAT = ''CSV'', FIRSTROW = 2$(BulkOptions), FIELDTERMINATOR = '','', ROWTERMINATOR = ''0x0a'', TABLOCK);';
EXEC (@sql);
SET @sql = N'BULK INSERT #dev FROM ''$(CsvDirectory)devices.csv'' WITH (FORMAT = ''CSV'', FIRSTROW = 2$(BulkOptions), FIELDTERMINATOR = '','', ROWTERMINATOR = ''0x0a'', TABLOCK);';
EXEC (@sql);

UPDATE #atm SET TerminalId = LTRIM(RTRIM(REPLACE(TerminalId, CHAR(13), ''))), VendorType = LTRIM(RTRIM(VendorType)), Model = LTRIM(RTRIM(Model)), Branch = NULLIF(LTRIM(RTRIM(Branch)), ''), City = NULLIF(LTRIM(RTRIM(City)), ''),
    Region = LTRIM(RTRIM(Region)), Country = NULLIF(UPPER(LTRIM(RTRIM(Country))), ''), Criticality = LTRIM(RTRIM(REPLACE(Criticality, CHAR(13), '')));
UPDATE #dev SET TerminalId = LTRIM(RTRIM(TerminalId)), DeviceClass = LTRIM(RTRIM(DeviceClass)), LogicalName = LTRIM(RTRIM(REPLACE(LogicalName, CHAR(13), '')));
DELETE #atm WHERE TerminalId IS NULL OR TerminalId = N'';
DELETE #dev WHERE TerminalId IS NULL OR TerminalId = N'';

INSERT #problem SELECT CONCAT(N'atms.csv: TerminalId "', TerminalId, N'" is longer than 32 characters.') FROM #atm WHERE LEN(TerminalId) > 32;
INSERT #problem SELECT CONCAT(N'atms.csv: TerminalId "', TerminalId, N'" appears ', COUNT(*), N' times.') FROM #atm GROUP BY TerminalId HAVING COUNT(*) > 1;
INSERT #problem SELECT CONCAT(N'atms.csv (', TerminalId, N'): VendorType "', VendorType, N'" is not a vendor with an active row in core.ATMVendor.')
FROM #atm a WHERE TRY_CAST(a.VendorType AS TINYINT) IS NULL OR NOT EXISTS (SELECT 1 FROM core.ATMVendor v WHERE v.VendorType = TRY_CAST(a.VendorType AS TINYINT) AND v.IsActive = 1);
INSERT #problem SELECT CONCAT(N'atms.csv (', TerminalId, N'): Region is required.') FROM #atm WHERE Region IS NULL OR Region = N'';
INSERT #problem SELECT CONCAT(N'atms.csv (', TerminalId, N'): Country "', Country, N'" is not two capital letters.') FROM #atm WHERE Country IS NOT NULL AND Country NOT LIKE '[A-Z][A-Z]';
INSERT #problem SELECT CONCAT(N'atms.csv (', TerminalId, N'): Criticality "', Criticality, N'" must be 0, 1 or 2.') FROM #atm WHERE TRY_CAST(Criticality AS TINYINT) IS NULL OR TRY_CAST(Criticality AS TINYINT) NOT IN (SELECT Value FROM ref.SiteCriticality);
INSERT #problem SELECT CONCAT(N'devices.csv (', TerminalId, N'): DeviceClass "', DeviceClass, N'" is not a device class.') FROM #dev WHERE TRY_CAST(DeviceClass AS TINYINT) IS NULL OR TRY_CAST(DeviceClass AS TINYINT) NOT IN (SELECT Value FROM ref.DeviceClass);
INSERT #problem SELECT CONCAT(N'devices.csv (', TerminalId, N'): LogicalName is required and at most 64 characters.') FROM #dev WHERE LogicalName IS NULL OR LogicalName = N'' OR LEN(LogicalName) > 64;
INSERT #problem SELECT CONCAT(N'devices.csv: ', TerminalId, N' lists ', DeviceClass, N' / ', LogicalName, N' ', COUNT(*), N' times.') FROM #dev GROUP BY TerminalId, DeviceClass, LogicalName HAVING COUNT(*) > 1;
INSERT #problem SELECT CONCAT(N'devices.csv: terminal "', d.TerminalId, N'" is in neither atms.csv nor core.ATM.') FROM #dev d
WHERE NOT EXISTS (SELECT 1 FROM #atm a WHERE a.TerminalId = d.TerminalId) AND NOT EXISTS (SELECT 1 FROM core.ATM x WHERE x.TerminalId = d.TerminalId);

IF EXISTS (SELECT 1 FROM #problem)
BEGIN
    SELECT Problem FROM #problem ORDER BY Problem;
    THROW 50110, 'The files have problems (listed above). Nothing was registered.', 1;
END;

BEGIN TRAN;
DECLARE @atmNew INT, @atmKept INT, @devNew INT, @devKept INT;
SELECT @atmKept = COUNT(*) FROM #atm a WHERE EXISTS (SELECT 1 FROM core.ATM x WHERE x.TerminalId = a.TerminalId);
INSERT core.ATM (TerminalId, VendorId, Model, Branch, City, Region, Country, SiteCriticality)
SELECT a.TerminalId, v.VendorId, ISNULL(a.Model, N''), a.Branch, a.City, a.Region, a.Country, CAST(a.Criticality AS TINYINT)
FROM #atm a JOIN core.ATMVendor v ON v.VendorType = CAST(a.VendorType AS TINYINT) AND v.IsActive = 1
WHERE NOT EXISTS (SELECT 1 FROM core.ATM x WHERE x.TerminalId = a.TerminalId);
SET @atmNew = @@ROWCOUNT;

SELECT @devKept = COUNT(*) FROM #dev d JOIN core.ATM x ON x.TerminalId = d.TerminalId
WHERE EXISTS (SELECT 1 FROM core.ATMDevice e WHERE e.AtmId = x.AtmId AND e.DeviceClass = CAST(d.DeviceClass AS TINYINT) AND e.LogicalName = d.LogicalName);
INSERT core.ATMDevice (AtmId, DeviceClass, LogicalName)
SELECT x.AtmId, CAST(d.DeviceClass AS TINYINT), d.LogicalName FROM #dev d JOIN core.ATM x ON x.TerminalId = d.TerminalId
WHERE NOT EXISTS (SELECT 1 FROM core.ATMDevice e WHERE e.AtmId = x.AtmId AND e.DeviceClass = CAST(d.DeviceClass AS TINYINT) AND e.LogicalName = d.LogicalName);
SET @devNew = @@ROWCOUNT;

SELECT @atmNew AS AtmsRegistered, @atmKept AS AtmsAlreadyRegistered, @devNew AS DevicesRegistered, @devKept AS DevicesAlreadyRegistered, CASE WHEN $(DryRun) = 1 THEN 'dry run: rolled back' ELSE 'committed' END AS Outcome;
IF $(DryRun) = 1 ROLLBACK; ELSE COMMIT;
GO
