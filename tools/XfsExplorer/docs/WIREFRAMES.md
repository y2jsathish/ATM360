# Screen wireframes

There are no screenshots: the WPF application can be compiled in the build environment but cannot be run there, and a picture that was not taken from a running application would be invented. These wireframes are drawn from the actual XAML (`src/UI/MainWindow.xaml`). Replace them with real screenshots after the first run on Windows.

Every screen has the same frame:

```
+--------------------------------------------------------------------------------------------+
| READ-ONLY | WFSGetInfo, WFSRegister, discovery and diagnostics only | Dispense, retract ... |   <- dark banner
+--------------------------------------------------------------------------------------------+
| Environment | Logical Services | Device Status | Cash Dispenser | Card Reader | Printer |    <- tabs
| PIN Pad | SIU | Events | Trace Viewer | Certification | Reports | Tools | Settings          |
+--------------------------------------------------------------------------------------------+
|                                  (tab content, below)                                      |
+--------------------------------------------------------------------------------------------+
| Status line: last action result                                                            |
+--------------------------------------------------------------------------------------------+
```
Indicator dots: green healthy, amber warning or busy, red error, grey unknown.

## Environment
```
[Capture environment]
+------------------------------------------------------------------------+
| Item                          | Value                                  |
| Machine                       | ATM-0042                               |
| Operating system              | Windows 10 IoT ... (10.0.19044)        |
| OS / process bitness          | 64-bit OS, 32-bit process              |
| XFS manager DLL               | C:\Windows\SysWOW64\msxfs.dll          |
| XFS manager DLL version       | 3.30.0.1                               |
| XFS manager loadable          | yes                                    |
| Detected vendor / model       | Diebold Nixdorf (ProBase) / unknown    |
+------------------------------------------------------------------------+
| Warnings (amber): Service provider 'X' names DLL 'y.dll', not found.   |
+------------------------------------------------------------------------+
```

## Logical Services
```
[Reload list] [Connect all] [Connect] [Disconnect] [Reconnect]
+-------------+-------------------+-------+-----------+-------------------------------------+
| State       | Logical name      | Class | Provider  | Detail                              |
| (green) Connected | CurrencyDispenser1 | CDM | DN_CDM | handle 101, service 3.30, SPI 3.20, 84 ms |
| (red)   Error     | IDCardUnit1        | IDC | DN_IDC | Service not found (result -43)            |
| (grey)  Disconnected | Camera1         | CAM | DN_CAM |                                           |
+-------------+-------------------+-------+-----------+-------------------------------------+
```

## Device Status (and the Cash Dispenser, Card Reader, Printer, PIN Pad, SIU tabs, which filter by class)
```
[Read status]
+--------------------------------+---------------------------------------------+
| (dot) Service  Cat  ms  Time   | [Parsed] [Raw] [JSON] [Hex]                 |
| (grn) CDM30    301  12  14:02  | deviceState: Online                         |
| (grn) CDM30    303  15  14:02  | rawDeviceCode: 0                            |
| (amb) IDC30    201  9   14:02  | signals: (none)                             |
+--------------------------------+---------------------------------------------+
```
The Hex tab shows the payload bytes: `0000  00 00 01 00 ...  ....`.

## Events
```
[Register for events] [Pause / Resume] [Clear]  Search: [______] [x] Warnings and errors only [Apply filter]
+---+---------------+---------+--------+------+------------------------+-------------+
|   | Time          | Service | Class  | Code | Event                  | Data        |
|red| 14:05:11.231  | CDM30   | System | 2    | WFS_SYSE_HARDWARE_ERROR| ...         |
|amb| 14:05:12.004  | IDC30   | System | 4    | WFS_SYSE_DEVICE_STATUS | ...         |
+---+---------------+---------+--------+------+------------------------+-------------+
```

## Trace Viewer
```
[Refresh]
+-----+---------------+------------+---------+----------------------------------------+
| #   | Time          | Kind       | Service | Summary                                |
| 14  | 14:02:01.100  | Status     | CDM30   | WFSGetInfo cat=301 ok in 12 ms, health Green |
| 15  | 14:02:01.101  | RawStructure| CDM30  | WFSRESULT req=7 hService=101 result=0 ...    |
+-----+---------------+------------+---------+----------------------------------------+
| Detail of the selected entry (hex dump, JSON or error text)                          |
+--------------------------------------------------------------------------------------+
```

## Certification
```
ATM model [DN 200]  Firmware [1.2.3]  ATM360 build [1.0.0]  Expected vendor [DN]
Tester [name]  [Run checks]  3 pass, 0 fail, 14 manual. Observations only; ...
[Cases] [DN ProBase checklist] [ATM360 compatibility] [Wizard]
+--------+----------------------------------+---------+------------------------------+
| Case   | Title                            | Outcome | Detail                       |
| GEN-002| Vendor is recognised ...         | Pass    | Expected 'DN', detected ...  |
| GEN-004| XFS manager stopped and restarted| Manual  | Needs the XFS manager ...    |
| CR-001 | Healthy reader with no card      | Pass    | IDC30: state Online, ...     |
+--------+----------------------------------+---------+------------------------------+
```

## Reports
```
Export folder [C:\ProgramData\ATM360\XfsExplorer\exports]   Vendor folder [DN]
[Export report package]
+-----------+------------------------------------------------------------+
| package   | ...\XfsExplorerPackage.zip                                 |
| XfsTrace  | ...\XfsTrace.zip                                           |
| report    | ...\CertificationReport.md / .json / .csv, ResultsMatrix.csv|
| report    | ...\DnProBaseChecklist.md, CompatibilityReport.md          |
| lab       | ...\LabFragment.json                                       |
+-----------+------------------------------------------------------------+
```

## Tools
```
XFS error decoder   [-43] [Decode]    ->  -43: ServiceNotFound / Kind: Configuration
Hex and structure inspector   (hex box) (layout box: name:type@offset) [Inspect] -> decoded fields
Pointer and raw memory viewer [0x7FF61234] [Inspect and read]  -> Readable / Unreadable + hex dump
```

## Settings
```
Safety: READ-ONLY. All command (execute) operations are blocked.
Database: C:\ProgramData\ATM360\XfsExplorer\explorer.db     Logs: ...\logs
XFS manager DLL override [_____________________] [Apply]
Keep stored sessions for [90] days  [Apply retention now]
```
