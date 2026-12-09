# ATM360 – Phase 5: Vendor Adapter Framework

| | |
|---|---|
| **Phase** | 5 of 15 – Vendor Adapter Framework |
| **Builds on** | Phases 1 to 4 (approved and merged) |
| **Deliverables** | This document; three libraries under [`src/Devices/`](../../src/Devices/) (`ATM.Devices.Abstractions`, `ATM.Devices.Xfs`, `ATM.Devices.Vendors`); 145 unit tests in [`tests/ATM.Devices.Tests/`](../../tests/ATM.Devices.Tests/) |
| **Target** | .NET 10, warnings-as-errors, nullable enabled |
| **Status** | Draft for approval |

## 0. What was verified, and what was not

| Verified here (Linux, .NET 10 SDK) | **Not** verified here |
|---|---|
| All three libraries compile with zero warnings. 145 new tests and the 66 Phase 4 tests pass, stable over five runs. | **Nothing was run against a real service provider.** The numeric status codes and structure layouts in [`XfsStatusCodes.cs`](../../src/Devices/ATM.Devices.Xfs/XfsStatusCodes.cs) were written from the CEN/XFS 3.x specification without your SDK headers. |
| The translation **logic**: every status code maps as designed, aggregation rules, cash-state derivation, unknown-code handling, extension rules, notification mapping, adapter detection, factory wiring, session ownership, DI. All six device classes are built by all six adapters. | The tests build their buffers from the same understanding of the layouts as the production reader, so they prove the logic and **cannot** prove the numbers. A wrong offset would pass the tests and fail in the lab. Section 9 lists exactly what to confirm. |
| Failure behaviour: a failing cash list does not fail the status, a hung session propagates, a corrupt count is rejected, a throwing subscriber is isolated. | Vendor behaviour. I do not have DN, NCR, Hyosung, GRG or OKI provider documentation, so vendor-specific tables ship empty and are filled from documentation or a lab capture (section 6). |

## 1. Solution structure

```
src/Devices/
  ATM.Devices.Abstractions   (no dependencies)
      interfaces: IATMDevice, ICardReader, ICashDispenser, ICashRecycler, IPrinter, IPINPad, ISIUDevice
      business objects: DeviceStatusSnapshot and its subtypes, CashUnitSnapshot, DeviceNotification, DeviceDescriptor
      enumerations from Phase 2 (DeviceState, CashState, VendorType, ...), DeviceSignal
  ATM.Devices.Xfs            -> Abstractions, XFS.Contracts
      translators (XFS bytes to business objects), strategy for vendor extension data,
      XFS-backed device implementations, XFS event to notification translation
  ATM.Devices.Vendors        -> Abstractions, Xfs, XFS.Contracts
      DNAdapter, NCRAdapter, HyosungAdapter, GRGAdapter, OKIAdapter, GenericXfsAdapter
      VendorAdapterFactory, XfsDeviceFactory, VendorProfile/options, DI registration
```

```mermaid
flowchart TB
  subgraph Consumers["Later phases"]
    MON["Phase 6 monitoring engine"]
  end
  subgraph Vendors["ATM.Devices.Vendors"]
    DF["XfsDeviceFactory"]
    AF["VendorAdapterFactory"]
    AD["DN / NCR / Hyosung / GRG / OKI / Generic adapters"]
  end
  subgraph XfsLayer["ATM.Devices.Xfs"]
    DEV["XfsCardReader, XfsCashDispenser, XfsCashRecycler,<br/>XfsPrinter, XfsPinPad, XfsSiuDevice"]
    TR["Translators + StatusMapping"]
    ST["IVendorExtrasStrategy"]
  end
  ABS["ATM.Devices.Abstractions<br/>interfaces + business objects"]
  XFS["XFS.Contracts (Phase 4)<br/>IXfsSession, IXfsManager, XfsResultView"]
  MON --> ABS
  MON --> DF
  DF --> AF
  AF --> AD
  AD --> DEV
  DEV --> TR
  TR --> ST
  DEV --> XFS
  DEV --> ABS
```

**Why three projects.** The monitoring engine, the API and the dashboard depend only on `Abstractions`, which has no XFS, native or vendor reference. `Xfs` holds everything that knows the CEN/XFS wire format and is the single place a layout correction is made. `Vendors` is the composition layer. A different integration (for example a vendor-native API later) would be another project implementing the same interfaces.

## 2. Architecture decisions

| # | Decision | Reason and consequence |
|---|---|---|
| **D1** | **The interfaces are read-only.** There is no method that commands hardware. | Monitoring cannot dispense, retract or reset by construction. Phase 4's execute gating stays as a second, independent barrier. |
| **D2** | **Standard XFS is translated identically for every vendor. Vendors differ only in data**: detection tokens and extension-key rules in a `VendorProfile`. | I cannot state vendor-specific facts with banking-grade confidence (section 6). Code that hard-codes guessed vendor behaviour would be worse than configuration that is empty until confirmed. Differences found in the lab become profile entries, or an override of `VendorAdapterBase.Build` for a genuinely different device. |
| **D3** | **Unknown never means fine.** An unrecognised status code yields `Unknown` plus an `UnrecognizedStatusCode` signal. Missing cash data yields `UnitsReported = false` plus `CashDataUnavailable`. An unexpected tamper-sensor value is `Unknown`, flagged, and never read as "clear". | A silent default is the classic way a monitoring system reports a failing ATM as healthy (Phase 2 rule 4). |
| **D4** | **Cash state is derived two ways and the disagreement is surfaced.** The device's own unit status and ATM360's count-versus-threshold rule are both kept; the worse wins; `StatesDisagree` marks "device says Ok, counts say Low or Empty". | Phase 2 section 6.2. A disagreement is itself diagnostic (stale counter, wrong threshold, mapping error). Only dispensing units are judged by thresholds: zero notes in a reject bin is good, not "Empty". |
| **D5** | **Paper is aggregated across supported sources.** `Out` only when every supported source is out; `Low` when any is low or out; `Jammed` wins. | A printer with one empty source and one full source can still print. Reporting `Out` would raise a false outage; reporting nothing would hide the depletion. Per-source states are kept for the dashboard. |
| **D6** | **Recyclers compose two XFS services**: dispense side (CDM) and the optional cash-in side (CIM). If no CIM is configured the acceptor fields are `Unknown` and `AcceptorReported = false`. | Recyclers are CDM plus CIM in XFS 3.x. The device state is the worse of the two modules. Not reporting a half is explicit rather than silent. |
| **D7** | **Vendor extension data (`lpszExtra`) is kept verbatim** in `VendorExtras` and optionally turned into signals by an `IVendorExtrasStrategy`. | Nothing the provider said is lost, and the common model is not polluted with vendor names. |
| **D8** | **The `lpszExtra` pointer is followed only for classes whose layout is confirmed** (`XfsLayoutOptions.ExtraPointerOffset`; null means "do not dereference"). Printer, PIN and SIU default to null. | A wrong pointer read is an access violation, which .NET cannot catch and which kills the process. Reading less is safer than reading a guessed offset. Fixed leading fields (device state, media, doors) are always read. |
| **D9** | **Detection is conservative.** Whole-word, case-insensitive tokens in the provider descriptions. No match, or more than one, resolves to the generic adapter. An explicit `DeviceDescriptor.Vendor` always wins. | Guessing the wrong vendor would apply the wrong vendor's extension rules. Whole-word matching stops "OKI" matching "Tokio". |
| **D10** | **Enumerations from Phase 2 live in `Abstractions`** as a shared kernel; the Phase 2 entities are not coded yet. | The translators must produce those exact values so that Phase 6 can write them to the Phase 3 tables without re-mapping. |
| **D11** | **A failing cash-unit read does not fail the status read.** Fatal errors (a hung or faulted session) still propagate. | The device state and safe door are valuable even when the cash list is unreadable; the failure is shown, not hidden (D3). Fatal errors mean the session is unusable and must reach the recovery logic. |

## 3. Interface model

```mermaid
classDiagram
  direction LR
  class IATMDevice {
    <<interface>>
    +Descriptor DeviceDescriptor
    +DeviceClass DeviceClass
    +Vendor VendorType
    +Notifications IObservable~DeviceNotification~
    +GetStatusAsync() DeviceStatusSnapshot
  }
  class IATMDevice_T["IATMDevice~TStatus~"] {
    <<interface>>
    +ReadStatusAsync() TStatus
  }
  class ICardReader { <<interface>> }
  class ICashDispenser { <<interface>> +GetCashUnitsAsync() }
  class ICashRecycler { <<interface>> +GetCashUnitsAsync() }
  class IPrinter { <<interface>> }
  class IPINPad { <<interface>> }
  class ISIUDevice { <<interface>> }
  IATMDevice <|-- IATMDevice_T
  IATMDevice_T <|-- ICardReader
  IATMDevice_T <|-- ICashDispenser
  IATMDevice_T <|-- ICashRecycler
  IATMDevice_T <|-- IPrinter
  IATMDevice_T <|-- IPINPad
  IATMDevice_T <|-- ISIUDevice

  class DeviceStatusSnapshot {
    <<abstract>>
    State DeviceState
    RawDeviceCode int
    Signals DeviceSignal[]
    VendorExtras dictionary
  }
  class CardReaderStatus
  class CashDispenserStatus { Units CashUnitSnapshot[] UnitsReported bool }
  class CashRecyclerStatus { Acceptor ModuleState AcceptorReported bool }
  class PrinterStatus { Paper PaperState Toner TonerState }
  class PinPadStatus { Encryptor EncryptorState }
  class SiuStatus { Doors Sensors }
  DeviceStatusSnapshot <|-- CardReaderStatus
  DeviceStatusSnapshot <|-- CashDispenserStatus
  CashDispenserStatus <|-- CashRecyclerStatus
  DeviceStatusSnapshot <|-- PrinterStatus
  DeviceStatusSnapshot <|-- PinPadStatus
  DeviceStatusSnapshot <|-- SiuStatus
```

`ICashRecycler` is deliberately not derived from `ICashDispenser`: its status type is a superset, and a consumer that handles recyclers should not silently also match dispensers.

## 4. How vendor-specific XFS responses become common business objects

This is the heart of the phase. The path has four stages, and only the last is vendor specific.

```mermaid
flowchart LR
  A["WFSRESULT.lpBuffer<br/>(packed C structure,<br/>alive only inside the callback)"] --> B["PayloadReader<br/>sequential field reads<br/>in specification order"]
  B --> C["StatusMapping<br/>raw WORD codes to common enums<br/>unknown to Unknown + signal"]
  C --> D["Derivations<br/>signals, paper aggregate,<br/>cash state two ways,<br/>door and sensor rules"]
  B --> E["lpszExtra key=value list<br/>(only where layout confirmed)"]
  E --> F["IVendorExtrasStrategy<br/>vendor profile rules to signals"]
  D --> G["Immutable snapshot<br/>(CardReaderStatus, ...)"]
  F --> G
```

1. **Decode (native to managed, once).** The translator runs inside the Phase 4 `XfsResultDecoder` callback, while the provider's memory is alive, and returns an immutable record. Nothing native escapes.
2. **Map codes.** Each class has a table in `StatusMapping`. The same WORD value means different things in different classes (`1` is "offline" for a device, "low" for paper, "not present" for media), so the tables are per field, never shared by number.
3. **Derive conclusions.** Signals (cash low, paper out, door open, tamper, retain bin full), the paper aggregate, the two-way cash state, and tamper from either the tamper sensor, the internal tamper sensor or a tampered door.
4. **Apply the vendor strategy.** The vendor's `lpszExtra` entries are parsed and matched against the vendor's `ExtraSignalRule`s. Rules are `key = value means signal`, held as configuration.

Reference table of the standard translations (all **[verify]** against your headers):

| Class | Fields used | Becomes |
|---|---|---|
| All | `fwDevice` 0..8 | `DeviceState` Online, Offline, PoweredOff, NoDevice, HardwareError, UserError, Busy, FraudAttempt, PotentialFraud; 7 and 8 also raise `FraudSuspected` |
| IDC (card reader) | media, retain bin, cards | `MediaState`, `RetainBinState`, count; signals `MediaJam`, `RetainBinHigh`, `RetainBinFull` |
| CDM (dispenser) | safe door, dispenser state, cash unit list | `DoorState`, `ModuleState`, `CashUnitSnapshot[]`; signals `SafeDoorOpen`, `CashUnitFault`, `CashLow`, `CashEmpty` |
| CIM (acceptor, recyclers) | safe door, acceptor state | `AcceptorSafeDoor`, `Acceptor`; composed with CDM |
| PTR (receipt printer) | media, paper sources, toner | `MediaState`, per-source and aggregate `PaperState`, `TonerState`; signals `PaperLow`, `PaperOut`, `PaperJam`, `TonerLow`, `TonerOut`, `MediaJam` |
| PIN | encryptor state | `EncryptorState`; signal `EncryptorNotReady` |
| SIU | doors, tamper, internal tamper, operator switch, seismic | `DoorReading[]`, `SensorReading[]`; signals `CabinetDoorOpen`, `SafeDoorOpen`, `Tamper` |

## 5. Patterns

| Pattern | Where |
|---|---|
| **Adapter** | `IVendorAdapter` and the five vendor adapters adapt each vendor's XFS service providers to the common interfaces. |
| **Factory** | `VendorAdapterFactory` (get or detect an adapter) and `XfsDeviceFactory` (open sessions, pick the adapter, build the device, clean up on failure). |
| **Strategy** | `IVendorExtrasStrategy` (`NullVendorExtrasStrategy`, `AliasMapExtrasStrategy`) chosen per vendor profile; the translators are the standard strategy for everything else. `VendorAdapterBase.Build` is the extension point for a vendor needing a different device class. |
| **Observer** | `DeviceNotificationSource`: one device's translated events fanned out to isolated subscribers, fed by the Phase 4 event dispatcher. |
| **Dependency Injection** | `AddAtm360DeviceAdapters(configure)` registers the six adapters, the two factories and `IOptions<VendorAdapterOptions>`; `AddAtm360Xfs` (Phase 4) supplies `IXfsManager`. |

```mermaid
sequenceDiagram
  participant App as Caller (Phase 6)
  participant DF as XfsDeviceFactory
  participant M as IXfsManager
  participant AF as VendorAdapterFactory
  participant AD as Vendor adapter
  participant D as XFS device
  App->>DF: CreateAsync(descriptor)
  DF->>M: StartAsync
  DF->>M: OpenSessionAsync(logical name, class)
  DF->>M: RegisterAsync(System, Service, User)
  alt descriptor.Vendor set
    DF->>AF: Get(vendor)
  else detect
    DF->>AF: Detect(service and SPI descriptions)
    AF-->>DF: adapter, or generic when none or ambiguous
  end
  DF->>AD: CreateDevice(descriptor, sessions, events)
  AD-->>DF: device
  DF-->>App: IATMDevice
  Note over DF: if any step fails, sessions opened so far are closed and the error rethrown
  App->>D: ReadStatusAsync
  D->>M: GetInfo on the session thread (Phase 4)
  D-->>App: immutable status snapshot
```

## 6. DN, NCR, Hyosung, GRG, OKI: what differs and what the framework does about it

**I do not have these vendors' provider documentation and will not invent it.** The honest position:

| Aspect | What the framework does |
|---|---|
| Standard status fields | Identical for all five. This is the bulk of what monitoring needs and is the point of CEN/XFS. |
| Vendor recognition | Whole-word tokens in the provider description text: DN `Diebold`, `Nixdorf`, `Wincor` (Wincor Nixdorf is DN's predecessor); NCR `NCR`; Hyosung `Hyosung`, `Nautilus` (Nautilus Hyosung is its former brand); GRG `GRG`; OKI `OKI`. These are the companies' own names, not claims about their SPs. Configurable; an explicit vendor in the device descriptor overrides. |
| Extension data (`lpszExtra`) | Kept verbatim for every vendor. Turning keys into signals needs the vendor's key names, which differ and change with SP version. Rules ship **empty** and are added per vendor in `VendorAdapterOptions.Profiles[...].ExtraSignalRules` once confirmed. |
| Logical names, supported XFS versions, extension categories | Not assumed. Logical names come from the ATM inventory (`DeviceDescriptor.LogicalName`); versions are negotiated by Phase 4. |
| Recycler topology | Modelled as CDM plus optional CIM. Whether a given vendor's recycler exposes the acceptor side as a CIM service is a per-ATM fact captured by `CashInLogicalName`. |
| Genuinely different behaviour | Override `VendorAdapterBase.Build` in that vendor's adapter. The extension point exists; nothing is overridden yet because I have no evidence it is needed. |

**To close this gap (recommended before Phase 6 goes to production):** capture one `GetInfo` status and cash unit result per device class from one ATM of each vendor, and a list of its `lpszExtra` keys. That converts section 6 from "mechanism" to "verified behaviour" and gives Phase 6 real fixtures.

## 7. ATM-specific considerations

* **Fail-safe reading.** Unknown codes, unreadable cash lists and unexpected sensor values are all visible, never defaulted to healthy (D3).
* **Tamper.** Any of: tamper sensor active, internal tamper sensor active, a door reported as tampered. Operator-switch and seismic readings are recorded but are information, not alarms; Phase 6 and 11 decide their severity with maintenance-window context (Phase 2 section 6.1).
* **Cash.** Both the device's conclusion and ATM360's are kept (D4). Nothing here decides *Out of Service*; that is a Phase 6 rule over the signals.
* **Event criticality.** Notifications mirror the Phase 4 queues: system events, service events and link diagnostics are critical; user and execute events are not.
* **32-bit providers.** Pointer widths follow `nint.Size`; the host must be x86 as noted in Phase 4. The cash unit and extras layouts read pointer fields with the process pointer size.

## 8. Risks and mitigations

| Risk | Impact | Mitigation |
|---|---|---|
| A status code or layout in section 9 is wrong | Wrong state shown, or an access violation on a mis-aimed pointer | Constants isolated in one file; pointer fields only followed where confirmed (D8); unknown codes flagged (D3); Phase 8 worker isolation contains a crash; lab checklist below. |
| Vendor extension names change with SP version | Missed vendor warnings | Rules are configuration and the raw extras are always kept, so a rule can be added and applied to history. |
| Misdetected vendor | Wrong rules applied | Conservative detection, ambiguity to generic, explicit vendor wins (D9). |
| Cash list unavailable | Cash invisible | `CashDataUnavailable` signal and `UnitsReported = false`; Phase 6 must alert on it rather than treat as no data. |
| Disagreeing cash states | Hidden counter problems | Kept and flagged (D4). |
| Recycler CIM not configured | Acceptor side unmonitored | Explicit `AcceptorReported = false`. |

**Lab acceptance checklist (per vendor, per device class):** compare each translated field to what the vendor's own diagnostic tool shows (state, media, paper, doors, cash counts); force each condition once (open the cabinet, remove paper, empty a cassette, trigger tamper) and confirm the signal; confirm the cash unit list decodes with the right denominations and counts; capture `lpszExtra` and add rules; confirm vendor detection from the real provider text.

## 9. Items to confirm against your `xfs*.h` headers **[verify]**

All in [`XfsStatusCodes.cs`](../../src/Devices/ATM.Devices.Xfs/XfsStatusCodes.cs) unless noted:

1. Category numbers: status = class number x 100 + 1; CDM cash unit info = 303.
2. Device state codes 0 to 8, which are common to every class.
3. Per-class codes: IDC media and retain bin, CDM door, dispenser and cash unit status, cash unit types (the recycling type value in particular), CIM door and acceptor, PTR media and supply, PIN encryptor, SIU door and sensor values.
4. SIU array sizes (16 each) and the door and auxiliary index positions.
5. Field order of the status structures and of the CDM cash unit structure (in `Translators.cs`), including the width of `bAppLock`.
6. `lpszExtra` offsets for IDC, CDM and CIM (`TranslationContext.cs`); printer, PIN and SIU are deliberately off until confirmed.

## 10. Deferred to later phases

Continuous monitoring, polling schedules, state cache and recovery (Phase 6); event correlation and replay (Phase 7); class-specific service event decoding such as cash-unit-changed events (Phases 6 and 7); persistence of snapshots (Phases 6 and 9); per-vendor rules filled from documentation or lab capture (Phase 5 follow-up, then Phase 15).

## 11. Approval requested

Approve Phase 5 so I can start **Phase 6 – Device Monitoring Engine**. Two things would make Phase 6 much stronger, and either can happen in parallel: sample `GetInfo` captures per vendor (section 6), and confirmation of the section 9 constants against your SDK headers. If neither is available I will proceed on the standard XFS behaviour and keep the lab checklists in each phase.
