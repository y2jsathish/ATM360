# Troubleshooting guide

| Symptom | Likely cause | What to do |
|---|---|---|
| Nothing happens when the exe is started (no window, no dialog, no log folder) | Died before startup finished: missing files next to the exe, blocked by application control or antivirus, or a runtime failure | Read `%TEMP%\ATM360-XfsExplorer-startup.log`; then Event Viewer > Windows Logs > Application; confirm the whole published folder (about 300 files) was copied, not just the exe |
| The app does not start; message about a bad image or "BadImageFormat" | A 64-bit process tried to load a 32-bit `msxfs.dll` | Use the **x86** build (`-r win-x86`). The checklist item DN-V04 reports this |
| "XFS manager DLL (msxfs.dll) was not found" | XFS manager not installed, or in a non-standard folder | Install the vendor XFS manager, or set the full path in Settings > XFS DLL override |
| Every service is red with "WFSStartUp failed" | XFS manager present but not running or misconfigured | Check the vendor XFS service; read the code with the Tools tab error decoder |
| `-43` ServiceNotFound | The logical name is not in the XFS registry for the view the manager reads | Compare the Environment tab's 32-bit and 64-bit registry views |
| `-48` Timeout on open | Service provider slow to start, or device not ready | Retry with *Reconnect*; check the device from the ATM application's diagnostics |
| `-32` Locked / `-13` DeviceNotReady | Another application holds the device | Stop and ask: do not try to take the device. Try again in the maintenance window |
| `-54` ConnectionLost | Device or provider dropped the link | Check cabling and the vendor service; record the time for the vendor |
| Status shows Parsed "Unknown" or the compatibility report lists an unknown code | The provider returned a value the Agent's mapping does not know, or a layout differs | Export and send. Do not edit the constants on the ATM |
| Hex view says "not captured" | Memory could not be verified readable (or not Windows) | Expected on non-Windows; on Windows report it with the export |
| GEN-003 fails | Blank model, firmware or ATM360 build | Fill the fields on the Certification tab |
| Vendor shows "unknown" | The registry has no recognisable vendor text | Enter the expected vendor; detection is a hint, not a fact |
| No events appear | Not registered, or the device raised none | Press *Register for events*; check the Trace tab for the registration note |
| Events tab says registered but stays empty | The XFS manager did not post to a message-only window on the DN200V | Read the Trace note (window mode and "message loop self-test"). The default is a hidden top-level window; to compare, close the tool, set `ATM360_XFS_WINDOW=messageonly`, start again, register, and trigger a card insert or door change. Send the export either way |
| Event name looks like `IDC_SERVICE_EVENT_201 (+1)` | Event ids are not named yet; the number after + is the offset in the class specification | The `Data` column holds the raw payload bytes as hex; send the export |
| "database is locked" | Two Explorer instances share the database | Close the other instance |

## Where to look
- Early startup log (written before anything else): `%TEMP%\ATM360-XfsExplorer-startup.log`
- Logs: `C:\ProgramData\ATM360\XfsExplorer\logs\xfsexplorer-YYYYMMDD.log` (falls back to `%LOCALAPPDATA%\ATM360\XfsExplorer` if ProgramData is not writable)
- Database: `C:\ProgramData\ATM360\XfsExplorer\explorer.db` (see `SQLITE-SCHEMA.md`)
- The Trace Viewer tab and the `XfsTrace.zip` export carry every call and result of the visit.

## Things that are unconfirmed on purpose
The DN ProBase version registry keys, the vendor detection hints and the XFS status layouts marked `[verify]` in `XfsStatusCodes.cs` were written without access to vendor headers or a real DN machine. The tool says "unknown" rather than guessing; confirm them on the first lab visit.
