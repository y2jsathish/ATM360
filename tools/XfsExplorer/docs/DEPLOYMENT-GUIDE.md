# Deployment guide

The Explorer is the **first validation tool** to run on an ATM before ATM360.Agent is deployed. It is an engineering tool, not part of production monitoring.

## 1. What it does to the ATM
- Reads the XFS registry configuration (read-only registry access).
- Opens logical services (`WFSOpen`), reads status (`WFSGetInfo`), registers for events (`WFSRegister`), closes the services again.
- Writes only to its own folder: `C:\ProgramData\ATM360\XfsExplorer` (database, logs, exports).
- Makes no network connections.
- **Never** issues `WFSExecute` / `WFSAsyncExecute`: no dispense, retract, card capture or eject, PIN operation, transaction or financial operation. The block is in code (see `README.md`), and a test fails the build if an execute call appears.

## 2. Caution that code cannot remove
Opening a service is read-only on the device, but it is still a session on a live XFS stack. Some service providers limit concurrent sessions or take a device lock. Therefore:
1. Run the first time on a **lab ATM**, not a production one.
2. On a production ATM, run only in a maintenance window with the ATM out of service for customers, and with the ATM application's change approval.
3. If a service answers `Locked (-32)` or `ConnectionLost (-54)`, stop and see the troubleshooting guide.

## 3. Prerequisites on the ATM
| Need | Notes |
|---|---|
| Windows with the vendor XFS manager installed | `msxfs.dll` in `SysWOW64` for a 32-bit XFS stack |
| Logical services configured | `HKLM\SOFTWARE\XFS` (or `WOW6432Node`) |
| Application control allow-list | Add the Explorer executable if the ATM locks down applications (DN ProBase machines commonly do). Use your vendor's process. |
| Write access to `C:\ProgramData\ATM360\XfsExplorer` | Run as the same account each time, or grant the group modify rights on that folder |
| .NET runtime | None if you published self-contained |

## 4. Install
1. Build and publish (see `BUILD.md`), sign per your policy.
2. Copy the `XfsExplorer` folder to the ATM through your approved software distribution, for example `C:\ATM360\XfsExplorer`.
3. Run `ATM360.XfsExplorer.exe` as a normal user. It never asks for elevation.

## 5. Uninstall
Delete the program folder. Delete `C:\ProgramData\ATM360\XfsExplorer` after you have collected the exports. Nothing else was changed on the machine.

## 6. Data handling
- Exports can contain machine name, XFS configuration, device status and raw status bytes. Treat them as internal.
- The tool reads no card data, PINs or key material. If a vendor payload nevertheless contains any, delete the export and report it: vendor case PN-004 treats that as a Critical defect.
- Default retention: 90 days or 200 sessions, whichever is smaller (Settings tab).

## 7. Next step
When the Explorer shows a clean result, add its exports to the vendor lab folder (`vendor-lab/<vendor>/evidence`) with the lab's `add-evidence` command, then deploy ATM360.Agent.
