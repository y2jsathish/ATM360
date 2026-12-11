# ATM360 XFS Explorer: first field run on a DN200V (ProBase)

Machine `ADB0XXXX`, Windows 10.0.19044, Diebold Nixdorf ProBase. Explorer 1.0.0, 32-bit process, read-only.
Data analysed: three export sets from 2026-12-11 (10:39, 10:54 and 11:12 local time, UTC+4), the Explorer logs and the registry exports you sent.
Items marked **[unconfirmed]** are my reading of the data, not facts.

## 1. Summary

| Question | Answer |
| --- | --- |
| Does the Explorer run on the ATM? | Yes, after the packaging problems in section 2 were fixed. |
| Can it load the XFS manager? | Yes: `C:\ProBase\bin\msxfs.dll`, version 1.12.0.2, API range 2.00 to 3.50. |
| Does it find the devices? | Yes: 13 logical services in `HKEY_USERS\.DEFAULT\XFS\LOGICAL_SERVICES`. |
| Can it open and read them? | Yes: 11 of 11 services opened, 11 of 11 status reads succeeded, raw bytes captured. |
| Did it stay read-only? | Yes. The safety audit shows only StartUp, CreateAppHandle, Open, GetInfo and FreeResult. No blocked call, no execute call. |
| Is the data correct? | Mostly. The cash dispenser matches reality. The card reader decode is **not** trusted yet (section 5). |
| Is ATM360.Agent ready for this ATM? | Not yet. Three Agent defaults must change first (section 6). |

## 2. What went wrong on the way, and the fix

| # | Symptom | Root cause | Fix |
| --- | --- | --- | --- |
| 1 | "TargetFramework value '' was not recognized" | My first source zip omitted the root `Directory.Build.props` | Zip rebuilt with all shared files |
| 2 | No window, no error on the ATM | Incomplete copy of the published folder (`WindowsBase.dll`, then `System.Runtime.Numerics.dll`, not loadable) | Copy the whole `out\XfsExplorer` folder as one zip |
| 3 | "msxfs.dll not found" | On this image the DLL lives in `C:\ProBase\bin`, not `SysWOW64` | PR 27: locator checks C:\ProBase\bin, an override and the `ATM360_XFS_DLL` variable |
| 4 | 0 logical services | They are under `HKU\.DEFAULT\XFS\LOGICAL_SERVICES`, not HKLM | PR 35 reads HKU\.DEFAULT and HKCU; PR 30 added "add by hand" as a fallback |
| 5 | Every open returned -47 `ServiceVersionTooLow` | This manager reads the version range with the two words swapped | PR 36: retry with swapped words only on version errors |
| 6 | Raw bytes not captured | Memory probe struct had a field that exists only in the 64-bit layout | PR 38 |

All six PRs (27, 30, 35, 36, 38 and the earlier startup log in 26) are merged.

## 3. Environment facts

- XFS manager started: version 3.00, API 2.00 to 3.50.
- 99 service providers registered (HKLM, 32-bit view). All use `dbdspi.dll`, with SP versions such as 1.29.0.9 (CDM/CIM), 1.18.0.1 (EPP), 1.4.0.2 (receipt printer).
- Registry layout: HKLM `WOW6432Node\XFS` holds `SERVICE_PROVIDERS`, `MANAGEMENT_PROVIDERS`, `PHYSICAL_SERVICES`, `XFS_MANAGER` and has no `LOGICAL_SERVICES`. The 13 logical services exist only in `HKU\.DEFAULT`. Logical names equal the provider names (for example `DN_CdmRm4V`).
- Two services have classes the Explorer does not know: `DN_ChkDepMod` (IPM) and `DN_VDM` (VDM). They are listed but not opened.
- `XFS_MANAGER`: shared-memory implementation, trace implementation `AgilisLogger`, trace level 26.
- ProBase version, ATM model and firmware could not be read from the registry (DN-V02 is Manual).

## 4. Devices

All opened with service version 3.50 (3.40 for `DN_PinRm4V`) and SPI version 3.00. Open times were 6 to 290 ms except the receipt printer once (6.1 s).

| Service | Class | State read | Health | Notes |
| --- | --- | --- | --- | --- |
| DN_PtrRcpt | PTR | Online, paper OK, media present | Green | Raw: device 0, media 0, paper[0] 0, remaining supplies 3 (not supported). Matches the other tool (paper Full). |
| DN_BarCodeScanner4 | PTR (as registered) | Online | Green | Registered with class PTR although the name says barcode scanner **[unconfirmed]**. |
| DN_BarCodeScanner4_BCR | BCR | not decoded | Gray | Status opens and reads, but the Agent has no translator for BCR. |
| DN_CdmRm4V | CDM | Online | Green or Amber | Raw: device 0, safe door 2, dispenser 1, stacker 0 (identical to the other tool). Door open confirmed by you, then closed in a later capture. 7 cash units counted. |
| DN_CimRm4V | CIM | Online, acceptor OK | Green | Reports safe door "Open" in the latest capture while the CDM did not. See section 5. |
| DN_EPPV8 | PIN | Online, encryptor ready | Green | Raw: device 0, encryptor status 0. |
| DN_PinRm4V | PIN | Busy (raw device code 6) | Amber | Busy is a valid code. It was busy on every read, so it may be a remote module that is always busy **[unconfirmed]**. |
| DN_SystemCtrlInt | SIU | Online | Green, then Amber | The latest capture shows the Tamper sensor Active, cabinet door Closed. Earlier captures showed none. Physical tamper state to be confirmed. |
| DN_IDCS8700, DN_SecDipCardRdr, DN_SecDipCardRdr_SAM1 | IDC | Online | Amber | Decoded as MediaJam and RetainBinFull. **Not trusted**, see section 5. |
| DN_ChkDepMod, DN_VDM | IPM, VDM | not opened | n/a | Unsupported classes. |

## 5. Open questions in the data

### 5.1 Card reader decoding
Raw status bytes for all three card services start `00 00 | 02 00 | 02 00 | 01 00 | 00 00 | …`, which the Agent reads as device 0, media 2, retain bin 2, security 1, cards 0. By the standard XFS constants 2 means "jammed" and "full", but you confirmed that no card is stuck, and the other test tool reports media none and retain bin none for the same reader. A SAM slot (`DN_SecDipCardRdr_SAM1`) returns the identical values, which also argues against a real jam.

Possible reasons **[unconfirmed]**: this service provider uses a different numbering than the Agent assumes, or the other tool maps these values differently. The Agent has the same decode, so it would raise a false "jam" alert in production. Do not release until this is settled.

Passive test that settles it (the Explorer stays read-only):
1. Read status with no card (now).
2. Insert a card by hand and read status again.
3. Remove it and read once more.
4. Send me the three exports. If media changes from 2 to another value, I can map the codes from evidence.

### 5.2 Safe door and tamper
- The CDM safe door value 2 matches the "open" code and you confirmed the door was open. Good.
- CIM and CDM may use different numbering for the same door. The latest CIM capture says "Open" while the CDM says no signal. Check the physical door state and tell me which is right.
- Tamper "Active" appeared only in the latest capture. Please confirm the cabinet.

### 5.3 Cash unit detail
The cash units (category 303) are read as a list pointed to by the header (7 units). The raw capture holds only the first 4096 bytes starting at the header, so the unit entries behind the pointer are not in the evidence. The other tool shows: CU4 AED 100 x20 Low, CU5 AED 500 x20 Low, CU6 AED 1000 x0 Missing, CU7 AED 500 x0 Empty, CU1 to CU3 retract and reject x0. I have not compared them with the Explorer.

### 5.4 Not tested yet
Events (0 recorded), capabilities (category x02), event registration, the 24-hour soak, XFS manager restart and transactions. GEN-003 fails only because model, firmware and ATM360 build were left blank.

## 6. What this means for ATM360.Agent

These apply to the production Agent, not the Explorer, and each needs a change before the first install:

1. **Version range encoding.** The Agent's default range (high word first) is rejected with -47 by this manager. The Explorer succeeded only with the words swapped. The Agent's StartUp call works either way.
2. **Logical service source.** The Agent must not assume `HKLM\SOFTWARE\XFS\LOGICAL_SERVICES`. On this image the names are in `HKU\.DEFAULT`. Ask the DN specialist which account the XFS manager resolves them for, and check that the Agent's service account sees the same names **[unconfirmed]**.
3. **Library path.** Configure the XFS manager path to `C:\ProBase\bin\msxfs.dll`.
4. **Status decode.** Resolve section 5.1 first.
5. **Missing translators.** BCR is opened but not decoded. IPM and VDM are unsupported. Decide whether the Agent needs them.

## 7. Certification and DN checklist (latest export)

Certification: 5 pass, 4 fail, 4 manual, 2 not applicable. These are observations, not a verdict.

| Case | Result | Reading |
| --- | --- | --- |
| GEN-002 vendor recognised | Pass | Explorer's own detection, not the Agent's. |
| GEN-003 versions recorded | Fail | Blank fields only. Enter model, firmware and ATM360 build in Settings. |
| GEN-007 vendor extras | Pass | Extras present on the card reader and the dispenser. |
| CR-001 reader healthy | Fail | Caused by the unresolved decode in 5.1. |
| CD-001 cassettes baseline | Pass | After the safe door was closed. |
| PR-001 paper baseline | Pass | |
| PN-001 encryptor ready | Fail | `DN_PinRm4V` is Busy. |
| SI-001 sensors and doors | Fail | Tamper reported Active. |
| BC-001 barcode present | Pass | Opened without error. |
| GEN-001, 004, 005, 006 | Manual | Need SDK headers, manager restart, a 24-hour soak and 200 transactions. |
| DP-001, CM-001 | Not applicable | No DEP or CAM service. |

DN checklist: DN-V01, V03 to V11 pass. DN-V02 (ProBase version) is manual.

## 8. Safety evidence

Across the latest export: 1 StartUp, 1 CreateAppHandle, 22 Open, 24 GetInfo, 24 FreeResult. Zero calls were blocked and none was an execute. The decision on 2026-12-11 is to keep the Explorer read-only. Active tests (read card, eject, shutter, dispense, test print) stay with your other test tool.

## 9. Next steps

| # | Action | Owner |
| --- | --- | --- |
| 1 | Run the three card-reader captures (no card, card in, card out) and send the exports | You |
| 2 | Confirm physical state: safe door, cabinet tamper, PIN module busy | You |
| 3 | Fill in model, firmware, ATM360 build and ProBase version in Settings, then re-run | You |
| 4 | Map the IDC status codes from evidence, then fix the Agent decode | Me, after step 1 |
| 5 | Agent change: version range encoding (needs your go-ahead, production code) | Me |
| 6 | Agent: logical service source, library path, BCR translator decisions | Both |
| 7 | Event test: start events, trigger doors, card and paper by hand, export | You |
| 8 | Ask the DN specialist which account the manager reads `HKU\.DEFAULT` for | You |
