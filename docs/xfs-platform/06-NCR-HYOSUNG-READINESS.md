# NCR and Hyosung readiness audit

Basis: actual source in this repository and the DN200V field findings. There is no NCR or Hyosung field data. Classes: **Safe** (vendor-neutral and covered by tests), **Risk** (probably right, unproven), **High Risk** (known to differ from DN or documented behaviour in a way that breaks), **Unknown** (no evidence).

## 1. Assumption audit

| # | Assumption in code | Where | Class | Why |
|---|---|---|---|---|
| 1 | msxfs.dll is in SysWOW64 or System32 | locator, probe | Risk | DN keeps it elsewhere; NCR APTRA and Hyosung locations not observed. `Xfs:CustomVendorPaths` covers it once known |
| 2 | XFS config in `HKLM\SOFTWARE\XFS` or `WOW6432Node\XFS` | `XfsRegistryScanner` | Risk | DN keeps LOGICAL_SERVICES in `HKU\.DEFAULT\XFS`. NCR and Hyosung may use HKLM; scanned either way. `WOSA/XFS_ROOT` is not scanned |
| 3 | Logical service names are provided by config | Agent | Risk | no check against the registry |
| 4 | WFSStartUp default version words work | `XfsOptions.ManagerVersions` | Risk | works on DN; unknown elsewhere. Negotiator retries swapped and wide |
| 5 | WFSOpen default words work | `ToDword` | **High Risk** | fails on DN (-47). Negotiator tries the documented encoding first for NCR and Hyosung, then swapped, so it works either way, in the Explorer only |
| 6 | Events arrive as WM_USER+8..+11 | `XfsEventMessageMap.Documented` | **High Risk** | wrong for DN. NCR and Hyosung unknown; the documented numbers are CEN/XFS style but the DN manager did not follow them. Explorer's unrecognised-message inspector and raw event decoder will show the real numbers; the event map for the Explorer is fixed to DN until E1 |
| 7 | Events go to a top-level window | `App.xaml.cs` (default) | Risk | needed on DN; harmless elsewhere |
| 8 | Vendor detected from registry/DLL text | resolver tokens `ncr`, `aptra`, `hyosung`, `nautilus` | Risk | tokens come from names, not from an observed machine |
| 9 | Status words follow the XFS spec | translators | Risk | DN card reader needed an override (media word 2 means Present); expect something similar |
| 10 | Card reader sends events when idle | Agent event design | **Unknown** | false on DN; Watch mode polls. Profile flag `CardReaderPushesIdleEvents` defaults true for NCR/Hyosung |
| 11 | SIU tamper index means tamper | SIU translator | Unknown | wrong on DN (mirrors the safe door). Default is "reliable" for NCR/Hyosung and could create false alarms |
| 12 | CDM safeDoor word is correct | translator | Unknown | authoritative on DN |
| 13 | lpszExtra offsets | `XfsLayoutOptions` | Risk | only IDC, CDM, CIM set; PTR, PIN, SIU not followed |
| 14 | Service classes supported | Explorer scans all | Safe | unknown classes reported, not dropped |
| 15 | Read-only | `ReadOnlyNativeApi`, deny-all execute | Safe | enforced by three controls, vendor independent |
| 16 | Raw capture and export | Explorer | Safe | records raw bytes, decoded value and trace |
| 17 | Unknown status values | translators | Safe | kept as `Unknown`/`extra.*`, not dropped |

## 2. Readiness verdict

| | NCR | Hyosung |
|---|---|---|
| Can the Explorer run read-only discovery and capture? | Yes (rows 14 to 17) | Yes |
| Will the Explorer open services? | Probably; negotiator covers both encodings | Same |
| Will the Explorer receive events? | Unknown until the message numbers are seen | Unknown |
| Can the Agent be deployed? | **No**: rows 5, 6 and 7 of the audit (04) are open for the Agent | **No** |
| Profile | `NcrProfile`, `FieldVerified = false` | `HyosungProfile`, `FieldVerified = false` |

Recommendation: run the Explorer on one NCR and one Hyosung machine before any Agent work. Nothing in the platform needs to change for that.

## 3. Test plan (same for both vendors; run the Explorer built from main)

Preconditions: machine owner approval, the Explorer is read-only (no dispense, capture, eject, PIN or transactions).

| Step | Action | Evidence to commit under `vendor-lab/<vendor>/` | Pass criterion |
|---|---|---|---|
| T1 | Run Explorer, Discover | `Environment/`, `Registry/` exports | DLL found, registry roots found, vendor resolved or Generic with a warning |
| T2 | Record DLL path, file version, manager string, XFS version range | `Environment/` | stored |
| T3 | Connect every logical service | `StatusCaptures/` | each service opens or -43 with a reason; record which version encoding worked and how many attempts |
| T4 | Read status for IDC, CDM, CIM, PTR, SIU, PIN | `StatusCaptures/` | raw words and decoded values side by side |
| T5 | Start events, open and close a door, insert and remove a card (physical actions by the operator), pull and push a module | `EventCaptures/` | message numbers seen; if none arrive, run the Unrecognised message view and the top-level window setting |
| T6 | Watch mode for 10 minutes while the operator does T5 actions | `EventCaptures/` | each physical change appears as STATUS_CHANGE |
| T7 | Compare against the DN mapping table | `Mappings/` | list every value that differs (card reader media word, SIU tamper, safe door) |
| T8 | Export certification report | `Certification/`, `ValidationReports/` | `ATM360.VendorCertification validate` runs on the folder (`ATM360.VendorCertification validate --root vendor-lab --vendor <id>`) |
| T9 | Record firmware and software versions, photos of the machine label | `Firmware/`, `Screenshots/` | present |

After T9: change the profile only for what T3 to T7 proved (event map, open attempt order, capabilities), set `FieldVerified = true` in a separate commit, add tests with the captured raw bytes (the Explorer's `EventCaptureTests` is the pattern).

Open risks specific to each:
- NCR: the APTRA manager may be a different DLL name or be 64-bit only. Check the process bitness (the Explorer is x86). If APTRA is 64-bit only the Explorer needs an x64 build, which does not exist.
- Hyosung: the MoniPlus stack may keep configuration outside `XFS` registry keys; confirm with T1.
