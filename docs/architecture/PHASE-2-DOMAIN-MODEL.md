# ATM360 – Phase 2: Domain Model

| | |
|---|---|
| **Phase** | 2 of 15 – Domain Model (UML only: no SQL, no C#) |
| **Builds on** | [Phase 1 – Solution Architecture](PHASE-1-SOLUTION-ARCHITECTURE.md), approved with decisions D1–D7 |
| **Layer** | `ATM360.Domain` (pure .NET, zero infrastructure dependencies) |
| **Status** | Draft for approval |

**Phase 1 decisions applied here:** read-only monitoring (D7) means the model has **no command or "request action" concepts**; capability-aware scoring (Phase 1 §6.6) means every device carries explicit capabilities and "Not Supported" is a first-class value; "silent ATM" is separated from "device in error" (Phase 1 §11); every event carries both device time and server time.

---

## 1. Modeling Principles

1. **One vendor-neutral model.** The domain contains no XFS types, no vendor names in behaviour. `VendorType` is descriptive data only. Vendor variation lives in adapters and profiles (Phase 1 §6), never in the domain.
2. **XFS-faithful states, ATM360-level conclusions.** `DeviceState` mirrors what XFS can report. Higher-level conclusions such as *Out Of Service*, *Cash Low* or *Door Open* are **derived** by domain rules and surfaced through `AlarmState`, `CashState`, `ATMStatus` and `Alert`, not stored as device states. This prevents the common mistake of mixing "what the hardware says" with "what operations concludes".
3. **Unknown is a value, not a default.** Every enum has `Unknown` (value 0). A device that has not reported is never assumed healthy.
4. **Small aggregates, referenced by identity.** Consistency boundaries are drawn around what must change together; everything else is linked by ID.
5. **Immutable value objects**, self-validating, compared by value.
6. **Domain events** record every meaningful state change; the event pipeline and alert engine consume them (Observer, Phase 1 §5).
7. **Time is always UTC**, event-time aware, with device time and received time kept separate.
8. **No cardholder data.** No entity or value object has a field that could carry PAN, track, PIN or key material (Phase 1 §10.4). The model enforces this by omission.

---

## 2. Aggregates and Boundaries

```mermaid
flowchart LR
    subgraph AtmAgg["Aggregate: ATM (root)"]
        ATM["ATM"]
        STAT["ATMStatus"]
        HEALTH["ATMHealth"]
        DEV["ATMDevice (and subtypes)"]
        DSTAT["DeviceStatus"]
        CASS["CashCassette"]
    end
    subgraph VendorAgg["Aggregate: ATMVendor (reference data)"]
        VEN["ATMVendor"]
    end
    subgraph AlertAgg["Aggregate: Alert (root)"]
        AL["Alert"]
        AH["AlertHistoryEntry"]
    end
    subgraph EventAgg["Aggregate: EventLog (append-only)"]
        EL["EventLog"]
    end

    ATM -->|"owns"| STAT
    ATM -->|"owns"| HEALTH
    ATM -->|"owns"| DEV
    DEV -->|"owns"| DSTAT
    DEV -->|"cash devices own"| CASS
    ATM -. "VendorId" .-> VEN
    AL -. "AtmId, DeviceId" .-> ATM
    EL -. "AtmId, DeviceId" .-> ATM
    AL -. "CausedByEventId" .-> EL
```

| Aggregate | Root | Why this boundary |
|---|---|---|
| **ATM** | `ATM` | A status change on a device must update the ATM's derived status and health atomically; cassette changes feed the cash device status. One ATM is the unit of consistency and of agent-side sequencing. |
| **ATMVendor** | `ATMVendor` | Slow-changing reference data with its own lifecycle (profile versions). |
| **Alert** | `Alert` | Alert lifecycle (open → acknowledge → resolve) and its history must be transactional and independent of the ATM aggregate's write rate. |
| **EventLog** | `EventLog` | Immutable facts, written at high volume, never loaded into other aggregates. |

Rules: aggregates reference each other **by ID only**; a use case modifies **one aggregate per transaction**; cross-aggregate reactions go through domain events.

---

## 3. Class Diagrams

### 3.1 ATM aggregate and device hierarchy

```mermaid
classDiagram
    direction TB

    class ATM {
        <<Aggregate Root>>
        +Guid AtmId
        +string TerminalId
        +Guid VendorId
        +string Model
        +SiteLocation Location
        +string OperatingSystem
        +string XfsVersion
        +string AgentVersion
        +int CellKey
        +DateTime LastHeartbeatUtc
        +MaintenanceWindow MaintenanceWindow
        +ATMStatus Status
        +ATMHealth Health
        +IReadOnlyList~ATMDevice~ Devices
        +RegisterDevice(device)
        +RemoveDevice(deviceId)
        +ApplyDeviceStatus(deviceId, status, observedAtUtc)
        +RecordHeartbeat(receivedAtUtc, agentSeq)
        +MarkSilent(nowUtc)
        +EnterMaintenance(window)
        +ExitMaintenance()
        +ApplyHealth(health)
    }

    class ATMVendor {
        <<Entity>>
        +Guid VendorId
        +VendorType Type
        +string Name
        +string ProfileVersion
        +IReadOnlyList~string~ SupportedXfsVersions
        +bool IsActive
    }

    class ATMStatus {
        <<Entity owned by ATM>>
        +ConnectivityState Connectivity
        +OperationalState Operational
        +bool InMaintenance
        +DateTime SinceUtc
        +string Reason
        +Recalculate(devices, connectivity, inMaintenance)
    }

    class ATMHealth {
        <<Entity owned by ATM>>
        +HealthScore Overall
        +HealthState State
        +HealthScore DeviceScore
        +HealthScore CashScore
        +HealthScore NetworkScore
        +HealthScore ServiceScore
        +HealthScore OsScore
        +HealthScore SecurityScore
        +DateTime CalculatedAtUtc
        +string AlgorithmVersion
    }

    class ATMDevice {
        <<Abstract Entity>>
        +Guid DeviceId
        +Guid AtmId
        +DeviceClass Class
        +string LogicalName
        +string Manufacturer
        +string Model
        +string SerialNumber
        +string FirmwareVersion
        +DeviceCapabilities Capabilities
        +DeviceStatus Status
        +ApplyStatus(status)
        +IsMonitored() bool
    }

    class DeviceStatus {
        <<Entity owned by Device>>
        +DeviceState State
        +AlarmState Alarm
        +string VendorDetail
        +int RawXfsStatusCode
        +DateTime ObservedAtUtc
        +DateTime ReceivedAtUtc
        +bool IsStale(nowUtc, maxAge) bool
    }

    class CardReader {
        +MediaState MediaStatus
        +int RetainBinCount
        +int RetainBinCapacity
        +bool CaptureBinFull
    }

    class CashDispenser {
        +ShutterState Shutter
        +bool SafeDoorOpen
        +IReadOnlyList~CashCassette~ Cassettes
        +TotalDispensableCash() Money
        +LowestCashState() CashState
        +ApplyCassetteInfo(cassettes)
    }

    class CashRecycler {
        +bool SupportsCashIn
        +int RecycleUnitCount
        +int DepositBinFillPercent
        +ApplyCashInStatus(status)
    }

    class ReceiptPrinter {
        +PaperState Paper
        +TonerState Toner
        +bool PrintHeadOk
        +bool JournalPresent
    }

    class PINPad {
        +bool EncryptionModuleAvailable
        +bool KeypadOk
    }

    class SIU {
        +IReadOnlyList~SensorReading~ Sensors
        +IReadOnlyList~DoorReading~ Doors
        +bool AnyTamperActive() bool
        +bool AnyDoorOpen() bool
        +bool SafeOpen() bool
    }

    class CashCassette {
        <<Entity owned by CashDispenser>>
        +Guid CassetteId
        +int UnitNumber
        +CassetteType Type
        +Denomination Denomination
        +CashLevel Level
        +CashState State
        +DateTime LastChangedUtc
        +ApplyReading(count, capacity, vendorStatus)
    }

    ATM "1" *-- "1" ATMStatus
    ATM "1" *-- "1" ATMHealth
    ATM "1" *-- "0..*" ATMDevice
    ATM "0..*" ..> "1" ATMVendor : VendorId
    ATMDevice "1" *-- "1" DeviceStatus
    ATMDevice <|-- CardReader
    ATMDevice <|-- CashDispenser
    CashDispenser <|-- CashRecycler
    ATMDevice <|-- ReceiptPrinter
    ATMDevice <|-- PINPad
    ATMDevice <|-- SIU
    CashDispenser "1" *-- "0..*" CashCassette
```

**Design notes**

* **`CashRecycler` extends `CashDispenser`.** A recycler dispenses and reports cash units exactly as a dispenser does, so every consumer of `CashDispenser` (cash screens, low-cash rules, forecasting) works on recyclers unchanged (Liskov). Cash-in specifics are additions. At the XFS level this hides the fact that some vendors expose a recycler as CDM + CIM units and others differently (Phase 1 §6.5); adapters merge the two views into one `CashRecycler`.
* **`ATMDevice` is abstract; the six required types are the concrete leaves.** Further XFS classes (camera, text terminal) arrive through a `GenericDevice` subtype later without changing the hierarchy.
* **`DeviceStatus` is a separate entity**, not fields on `ATMDevice`, so the current snapshot can be replaced atomically and mapped to a "current state" read model, while history lives in `EventLog`.
* **`ATMStatus` vs `DeviceStatus`:** the former is a *derived* conclusion about the whole machine; it is recalculated by a domain rule whenever a device status, connectivity or maintenance flag changes.

### 3.2 Cash model

```mermaid
classDiagram
    direction LR

    class CashDispenser {
        +Cassettes
        +TotalDispensableCash() Money
        +LowestCashState() CashState
    }

    class CashCassette {
        +Guid CassetteId
        +int UnitNumber
        +CassetteType Type
        +Denomination Denomination
        +CashLevel Level
        +CashState State
        +ApplyReading(count, capacity, vendorStatus)
        +DetectReplenishment(previousLevel) bool
    }

    class CashLevel {
        <<Value Object>>
        +int Count
        +int Capacity
        +int LowThreshold
        +int HighThreshold
        +decimal Percent
        +bool IsLow
        +bool IsEmpty
        +bool IsNearFull
        +WithCount(count) CashLevel
    }

    class Denomination {
        <<Value Object>>
        +string CurrencyCode
        +int FaceValue
        +Money ValueOf(noteCount) Money
    }

    class Money {
        <<Value Object>>
        +string CurrencyCode
        +decimal Amount
        +Add(other) Money
    }

    class CassetteType {
        <<enumeration>>
        Unknown
        Dispense
        Recycle
        Deposit
        Reject
        Retract
        Coin
    }

    class CashState {
        <<enumeration>>
        Unknown
        Ok
        Low
        Empty
        High
        Full
        Inoperative
        Missing
        NotConfigured
        Manipulated
    }

    CashDispenser "1" *-- "0..*" CashCassette
    CashCassette *-- CashLevel
    CashCassette *-- Denomination
    CashCassette --> CassetteType
    CashCassette --> CashState
    Denomination ..> Money : produces
```

**Why both `CashLevel` and `CashState`:** the vendor supplies a status code (what the device concluded), and ATM360 independently computes level from counts and its own thresholds. Disagreement between them is itself diagnostic (e.g. a vendor reporting OK while count is zero) and is raised as a data-quality warning rather than silently resolved.

### 3.3 Alerts, events and health

```mermaid
classDiagram
    direction TB

    class Alert {
        <<Aggregate Root>>
        +Guid AlertId
        +Guid AtmId
        +Guid DeviceId
        +string AlertType
        +AlertSeverity Severity
        +AlertState State
        +string CorrelationKey
        +int OccurrenceCount
        +DateTime FirstSeenUtc
        +DateTime LastSeenUtc
        +DateTime AcknowledgedAtUtc
        +string AcknowledgedBy
        +DateTime ResolvedAtUtc
        +Guid CausedByEventId
        +bool Replayed
        +Raise() Alert
        +Acknowledge(user, nowUtc)
        +RecordOccurrence(nowUtc)
        +Escalate(newSeverity, reason)
        +Resolve(reason, nowUtc)
        +Suppress(reason, untilUtc)
    }

    class AlertHistoryEntry {
        <<Entity owned by Alert>>
        +Guid EntryId
        +DateTime AtUtc
        +AlertAction Action
        +string Actor
        +AlertState FromState
        +AlertState ToState
        +string Notes
    }

    class EventLog {
        <<Aggregate Root - immutable>>
        +Guid EventId
        +Guid AtmId
        +Guid DeviceId
        +long AgentSequence
        +EventClass Class
        +string EventType
        +AlertSeverity Severity
        +DateTime DeviceTimeUtc
        +DateTime ReceivedTimeUtc
        +bool Replayed
        +IReadOnlyDictionary Attributes
        +string CorrelationKey
    }

    class ATMHealth {
        +HealthScore Overall
        +HealthState State
    }

    class HealthScore {
        <<Value Object>>
        +int Value
        +HealthState Band
        +Weighted(parts) HealthScore
        +Min(other) HealthScore
    }

    class AlertSeverity {
        <<Value Object>>
        +SeverityLevel Level
        +int Rank
        +bool PagesOnCall
        +bool IsAtLeast(other) bool
    }

    class AlertState {
        <<enumeration>>
        Open
        Acknowledged
        Suppressed
        Resolved
        Closed
    }

    class EventClass {
        <<enumeration>>
        Unknown
        System
        Service
        Execute
        User
        Agent
    }

    Alert "1" *-- "1..*" AlertHistoryEntry
    Alert *-- AlertSeverity
    Alert --> AlertState
    EventLog *-- AlertSeverity
    EventLog --> EventClass
    ATMHealth *-- HealthScore
    Alert ..> EventLog : CausedByEventId
```

`EventClass` mirrors the four XFS event classes (System, Service, Execute, User) plus `Agent` for events generated by the ATM360 agent itself (reconnects, outbox overflow). `EventLog.Attributes` is a **schema-validated, allow-listed** bag; unknown keys never reach the domain (Phase 1 §10.4).

### 3.4 Value objects and enumerations

```mermaid
classDiagram
    direction LR

    class CashLevel { <<Value Object>> }
    class HealthScore { <<Value Object>> }
    class AlertSeverity { <<Value Object>> }
    class SiteLocation {
        <<Value Object>>
        +string Branch
        +string City
        +string Region
        +string Country
        +decimal Latitude
        +decimal Longitude
        +SiteCriticality Criticality
    }
    class DeviceCapabilities {
        <<Value Object>>
        +bool ReportsCassetteLevels
        +bool HasTamperSensor
        +bool ReportsCashUnitEvents
        +bool ReportsPaperLevel
        +bool Supports(capability) bool
    }
    class MaintenanceWindow {
        <<Value Object>>
        +DateTime StartUtc
        +DateTime EndUtc
        +string Reason
        +string Reference
        +Contains(instantUtc) bool
    }
    class SensorReading {
        <<Value Object>>
        +SensorType Type
        +string Name
        +bool Active
        +AlarmState Alarm
    }
    class DoorReading {
        <<Value Object>>
        +DoorType Door
        +bool IsOpen
        +bool IsLocked
    }

    class DeviceState {
        <<enumeration>>
        Unknown
        Online
        Offline
        PoweredOff
        NoDevice
        HardwareError
        UserError
        Busy
        FraudAttempt
        PotentialFraud
    }
    class AlarmState {
        <<enumeration>>
        Unknown
        Clear
        Raised
        Acknowledged
        Latched
    }
    class VendorType {
        <<enumeration>>
        Unknown
        DieboldNixdorf
        NCR
        Hyosung
        GRG
        OKI
        GenericXfs
    }
    class HealthState {
        <<enumeration>>
        Unknown
        Healthy
        Degraded
        Critical
    }
    class ConnectivityState {
        <<enumeration>>
        Unknown
        Connected
        Silent
        Disconnected
    }
    class OperationalState {
        <<enumeration>>
        Unknown
        InService
        Degraded
        OutOfService
        Maintenance
    }
    class DeviceClass {
        <<enumeration>>
        CardReader
        CashDispenser
        CashRecycler
        ReceiptPrinter
        PINPad
        SIU
        Other
    }
    class SeverityLevel {
        <<enumeration>>
        Info
        Warning
        Minor
        Major
        Critical
    }

    SiteLocation ..> SiteCriticality
    SensorReading --> SensorType
    SensorReading --> AlarmState
    DoorReading --> DoorType
    AlertSeverity --> SeverityLevel
    HealthScore --> HealthState
```

Supporting enumerations (full member lists in §5): `SiteCriticality`, `SensorType`, `DoorType`, `MediaState`, `PaperState`, `TonerState`, `ShutterState`, `AlertAction`, `CassetteType`, `CashState`, `AlertState`, `EventClass`.

---

## 4. Entity Specifications

| Entity | Purpose | Identity | Key invariants |
|---|---|---|---|
| **ATM** | The monitored terminal; aggregate root. | `AtmId` (GUID); `TerminalId` is the unique bank-assigned business key. | `TerminalId` unique and immutable. At most one device per (`Class`, `LogicalName`). Devices only change through the root. `CellKey` set at creation (Phase 1 §8.2 sharding path). A non-null `MaintenanceWindow` must have `End > Start`. |
| **ATMVendor** | Reference data for a vendor and its profile version. | `VendorId`; `Type` unique among active vendors. | `ProfileVersion` follows semantic versioning; `Type=Unknown` is not assignable to a registered ATM. |
| **ATMDevice** | Common base for hardware modules. | `DeviceId`. | `Class` matches concrete subtype. `Status` never null (starts `Unknown`). Capabilities are set at inventory and replaced as a whole. |
| **CashDispenser** | Dispense-only cash module (XFS CDM). | inherits. | Cassette `UnitNumber` unique. `LowestCashState` ignores `NotConfigured` units. |
| **CashRecycler** | Dispense + cash-in (CDM+CIM view merged). | inherits. | `SupportsCashIn` must be true to accept cash-in status. |
| **CardReader** | Card reader (XFS IDC). | inherits. | Retain-bin count never negative; never exceeds capacity without a `CaptureBinFull` flag. **No card data of any kind.** |
| **ReceiptPrinter** | Receipt/journal printer (XFS PTR). | inherits. | `Paper` and `Toner` default `Unknown`, which is excluded from scoring. |
| **PINPad** | PIN pad health only (XFS PIN). | inherits. | Model has **no** key, PIN or encryption-material fields. |
| **SIU** | Sensors and indicators (doors, safe, tamper, vibration). | inherits. | Door/sensor names unique within the SIU; mapping to canonical `SensorType`/`DoorType` done by adapters. |
| **CashCassette** | One cash unit. | `CassetteId`; business key (`DeviceId`, `UnitNumber`). | `0 ≤ Count ≤ Capacity` (violations flagged as data-quality, not rejected, because vendors can transiently over-report). |
| **ATMStatus** | Derived whole-machine state. | owned by ATM (1:1). | Recomputed only by the ATM root; `OutOfService` if any critical device is in `HardwareError`/`Offline`/`NoDevice` (see §6). |
| **DeviceStatus** | Latest observed snapshot of one device. | owned by device (1:1). | `ObservedAtUtc ≤ ReceivedAtUtc` allowing documented clock skew tolerance; older snapshots never replace newer ones (see §6). |
| **ATMHealth** | Latest calculated health index. | owned by ATM (1:1). | `Overall` between 0 and 100; component scores for unsupported capabilities are excluded, not zero. |
| **Alert** | An actionable condition with lifecycle. | `AlertId`; dedupe key (`AtmId`, `DeviceId`, `AlertType`) among non-resolved alerts. | Only one open alert per dedupe key; severity may only escalate while open unless explicitly re-evaluated; `Resolved` requires a reason. |
| **EventLog** | An immutable fact observed at the edge. | `EventId` (edge-generated GUID, idempotency key); `(AtmId, AgentSequence)` unique. | Never updated or deleted by application code; only retention removes it. |

### Value object specifications

| Value object | Rules |
|---|---|
| **CashLevel** | `Capacity > 0`; `0 ≤ Count`; `Percent = Count / Capacity × 100`, rounded to 1 decimal; `LowThreshold < HighThreshold ≤ Capacity`; thresholds default from site/denomination configuration; `IsLow` ⇔ `Count ≤ LowThreshold` and `Count > 0`; `IsEmpty` ⇔ `Count = 0`; `IsNearFull` ⇔ `Count ≥ HighThreshold` (meaningful for deposit/recycle units). Immutable. |
| **HealthScore** | Integer 0–100 inclusive; constructor rejects out-of-range; `Band` derived (see §5.4); supports weighted combination and `Min` ("worst of" aggregation). |
| **AlertSeverity** | Wraps `SeverityLevel` with ordering rank (Info 1 … Critical 5), `IsAtLeast` comparison and a policy flag for paging. Immutable; equality by level. |
| **Denomination / Money** | Currency is ISO 4217; arithmetic only between equal currencies; no floating point (`decimal`). |
| **SiteLocation** | Region and `Criticality` drive alert thresholds and escalation (Phase 11). |
| **DeviceCapabilities** | Declared by adapter at inventory; the single source for "Not Supported" handling. |
| **MaintenanceWindow** | Planned replenishment or service visit. Tamper outside any window is always critical (Phase 1 §11). |

---

## 5. Enumerations (complete members)

### 5.1 `DeviceState` (mapped from XFS device status)

| Member | XFS meaning (typical `WFS_*_DEV*`) | Notes |
|---|---|---|
| `Unknown` (0) | Never reported | Treated as not-healthy for display, excluded from scoring until first report |
| `Online` | Device online | |
| `Offline` | Device offline | Includes operator-set offline |
| `PoweredOff` | Device powered off | |
| `NoDevice` | Device not present | Capability gap vs. fault is decided by `DeviceCapabilities` |
| `HardwareError` | Hardware error | Covers mechanical failures; the *kind* is in `VendorDetail`/event type |
| `UserError` | User error (e.g. media jam from customer) | Usually transient |
| `Busy` | Device busy | Never an alert by itself |
| `FraudAttempt` | Fraud attempt detected | Security alert path |
| `PotentialFraud` | Potential fraud | Security alert path |

### 5.2 Other enumerations

| Enumeration | Members |
|---|---|
| **AlarmState** | `Unknown`, `Clear`, `Raised`, `Acknowledged`, `Latched` (tripped, then cleared by hardware but not yet reset by an authorized person; used for tamper/door) |
| **CashState** | `Unknown`, `Ok`, `Low`, `Empty`, `High`, `Full`, `Inoperative`, `Missing`, `NotConfigured`, `Manipulated` |
| **VendorType** | `Unknown`, `DieboldNixdorf`, `NCR`, `Hyosung`, `GRG`, `OKI`, `GenericXfs` |
| **HealthState** | `Unknown`, `Healthy`, `Degraded`, `Critical` |
| **ConnectivityState** | `Unknown`, `Connected`, `Silent` (heartbeats missed; cause unknown), `Disconnected` (explicit close or confirmed network down) |
| **OperationalState** | `Unknown`, `InService`, `Degraded`, `OutOfService`, `Maintenance` |
| **DeviceClass** | `CardReader`, `CashDispenser`, `CashRecycler`, `ReceiptPrinter`, `PINPad`, `SIU`, `Other` |
| **SeverityLevel** | `Info`, `Warning`, `Minor`, `Major`, `Critical` |
| **AlertState** | `Open`, `Acknowledged`, `Suppressed`, `Resolved`, `Closed` |
| **AlertAction** | `Raised`, `OccurrenceAdded`, `Escalated`, `Acknowledged`, `Suppressed`, `Unsuppressed`, `Resolved`, `Closed`, `AutoResolved`, `Reopened` |
| **EventClass** | `Unknown`, `System`, `Service`, `Execute`, `User`, `Agent` |
| **CassetteType** | `Unknown`, `Dispense`, `Recycle`, `Deposit`, `Reject`, `Retract`, `Coin` |
| **MediaState** | `Unknown`, `Present`, `NotPresent`, `Jammed`, `Entering`, `Latched` |
| **PaperState** | `Unknown`, `Ok`, `Low`, `Out`, `Jammed`, `NotSupported` |
| **TonerState** | `Unknown`, `Ok`, `Low`, `Out`, `NotSupported` |
| **ShutterState** | `Unknown`, `Closed`, `Open`, `Jammed`, `NotSupported` |
| **SensorType** | `Tamper`, `Vibration`, `Seismic`, `Heat`, `Proximity`, `Cabinet`, `Other` |
| **DoorType** | `Cabinet`, `Safe`, `Vault`, `Front`, `Rear`, `Other` |
| **SiteCriticality** | `Standard`, `High`, `Critical` |

### 5.3 Why `DeviceState` and the operational conclusions are separate

The brief's monitoring list (Online, Offline, Mechanical Error, Hardware Error, Warning, Out Of Service, Cash Low, Paper Low, Tamper, Door Open, Safe Open) mixes **three different kinds of fact**. The model places each where it belongs so the monitoring engine (Phase 6) needs no special cases:

| Condition from the brief | Where it lives | How it is derived |
|---|---|---|
| Online / Offline | `DeviceState.Online` / `Offline` | Direct XFS status |
| Hardware Error | `DeviceState.HardwareError` | Direct XFS status |
| Mechanical Error | `DeviceState.HardwareError` + event type `MechanicalFault` + `VendorDetail` | Event classification by adapter/profile |
| Warning | `DeviceStatus.Alarm = Raised` with `SeverityLevel.Warning`, or `OperationalState.Degraded` | Domain rule (see §6) |
| Out Of Service | `OperationalState.OutOfService` on `ATMStatus` | Derived from critical-device rule |
| Cash Low | `CashState.Low` on a cassette, rolled up to the dispenser | `CashLevel` thresholds + vendor status |
| Paper Low | `PaperState.Low` on `ReceiptPrinter` | Direct from PTR status |
| Tamper | `SensorReading(Tamper).Active` with `AlarmState` | SIU mapping |
| Door Open / Safe Open | `DoorReading.IsOpen` (`Cabinet` / `Safe`) | SIU mapping |

### 5.4 `HealthScore` to `HealthState` bands (provisional, finalized in Phase 12)

| Score | `HealthState` |
|---|---|
| 80–100 | `Healthy` |
| 50–79 | `Degraded` |
| 0–49 | `Critical` |
| no valid inputs | `Unknown` |

---

## 6. Domain Behaviour and Rules

### 6.1 Device and ATM state rules

```mermaid
stateDiagram-v2
    [*] --> Unknown
    Unknown --> Online : first good status
    Online --> Busy : transaction in progress
    Busy --> Online : completed
    Online --> HardwareError : fault reported
    Online --> UserError : user-induced fault
    UserError --> Online : cleared
    HardwareError --> Online : recovered
    Online --> Offline : taken offline
    Offline --> Online : brought online
    Online --> PoweredOff : power loss
    PoweredOff --> Online : power restored
    Online --> NoDevice : module removed
    NoDevice --> Online : module restored
    Online --> FraudAttempt : fraud condition
    FraudAttempt --> Online : cleared by operator
```

**Rules applied by the ATM aggregate when a status arrives**

1. **Ordering:** a `DeviceStatus` with `ObservedAtUtc` older than the current one is recorded as an event but **does not overwrite** current state. This makes replay after an outage safe (Phase 1 §4.4).
2. **ATM derivation (`ATMStatus.Recalculate`):**
   * `Maintenance` if inside a `MaintenanceWindow`, except that tamper conditions are still reported as critical.
   * `OutOfService` if the **dispenser/recycler** is `HardwareError`, `Offline`, `PoweredOff` or `NoDevice`, **or** the SIU reports an active tamper, **or** the card reader is down and the ATM has no alternative service role. The critical-device set is configurable per site profile.
   * `Degraded` if any non-critical device is in error, any cassette `Low`/`Empty` on a non-last denomination, or any alarm `Raised` at Warning level.
   * `InService` otherwise.
   * `Unknown` until at least one device has reported.
3. **Connectivity is orthogonal.** A `Silent` ATM keeps its last known `Operational` state flagged *stale*; it is never shown as healthy. Operations sees both facts separately.
4. **Capability gating:** a state that depends on an unsupported capability yields "Not Supported", never a default `Ok`.
5. **Stale statuses:** a `DeviceStatus` older than the class-specific max age is flagged stale and excluded from scoring until refreshed.

### 6.2 Cash rules

* `CashCassette.ApplyReading` recalculates `CashLevel`, derives `CashState` from vendor status first, then from thresholds, and records disagreement.
* **Replenishment detection:** a count increase above a configurable jump with a maintenance window (or door/safe open event) in proximity marks `LastChangedUtc` and emits `CassetteReplenished`. A rise **without** supporting evidence emits a data-quality warning, because it can indicate a counter reset or a mapping error. This is the basis for cash-out prediction (Phase 14).
* **Dispenser roll-up:** `LowestCashState` is the worst state among configured units; `OutOfService` logic considers whether **any** denomination can still be dispensed.

### 6.3 Alert lifecycle

```mermaid
stateDiagram-v2
    [*] --> Open : Raise
    Open --> Open : RecordOccurrence
    Open --> Acknowledged : Acknowledge
    Open --> Suppressed : Suppress
    Acknowledged --> Suppressed : Suppress
    Suppressed --> Open : window ends and condition persists
    Open --> Resolved : Resolve or clearing event
    Acknowledged --> Resolved : Resolve or clearing event
    Suppressed --> Resolved : condition cleared
    Resolved --> Open : recurs within reopen window
    Resolved --> Closed : retention / manual close
    Closed --> [*]
```

Rules: one open alert per dedupe key (recurrences increment `OccurrenceCount`); severity only escalates while open; replayed events (`Replayed = true`) may update or resolve alerts but **never page** for conditions older than the stale-alert threshold; every transition writes an `AlertHistoryEntry`.

### 6.4 Domain events

| Event | Raised by | Consumers |
|---|---|---|
| `AtmRegistered`, `DeviceRegistered`, `DeviceRemoved` | ATM | Persistence, inventory views |
| `DeviceStateChanged` | ATM | Alert engine, SignalR, health recalculation |
| `DeviceAlarmRaised`, `DeviceAlarmCleared` | ATM | Alert engine |
| `CashLevelChanged`, `CashStateChanged` | CashCassette via ATM | Alert engine, forecasting |
| `CassetteReplenished` | CashCassette via ATM | Forecasting, KPI |
| `AtmOperationalStateChanged` | ATM | Dashboard, alert engine |
| `AtmWentSilent`, `AtmReconnected` | ATM | Alert engine, availability KPI |
| `AtmEnteredMaintenance`, `AtmExitedMaintenance` | ATM | Alert suppression |
| `HealthRecalculated` | ATM | Dashboard, trend store |
| `AlertRaised`, `AlertEscalated`, `AlertAcknowledged`, `AlertResolved` | Alert | Notifications, dashboard, audit |

### 6.5 Domain services (interfaces only, implemented in later phases)

| Service | Responsibility | Phase |
|---|---|---|
| `IDeviceStateEvaluator` | Rules in §6.1 | 6 |
| `IHealthCalculator` | Component and overall scoring | 6, 12 |
| `ICashLevelPolicy` | Resolve thresholds by site/denomination | 6 |
| `IAlertPolicy` | Severity matrix, dedupe key, suppression | 11 |

---

## 7. XFS to Domain Mapping (the contract adapters must honour)

Adapters translate vendor XFS responses into these canonical values (Phase 5). The domain never sees raw XFS codes except in `DeviceStatus.RawXfsStatusCode` for diagnostics.

| XFS class | XFS information | Domain target |
|---|---|---|
| IDC | Status (device, media, retain bin) | `CardReader.Status`, `MediaStatus`, `RetainBin*` |
| CDM | Status, cash unit info, positions, shutter, safe door | `CashDispenser`, `CashCassette`, `Shutter`, `SafeDoorOpen` |
| CIM | Status, cash-in unit info | `CashRecycler` cash-in members, deposit/retract `CashCassette` |
| PTR | Status (paper, toner, head) | `ReceiptPrinter` members |
| PIN | Status (device, encryptor module) | `PINPad` (health only) |
| SIU | Status (sensors, doors, indicators) | `SIU.Sensors`, `Doors` |
| any | `WFS_SYSTEM_EVENT` | `EventLog` (`System`) and connectivity effects |
| any | `WFS_SERVICE_EVENT` | `EventLog` (`Service`), state changes |
| any | `WFS_USER_EVENT` | `EventLog` (`User`), e.g. low/empty/threshold notices |
| any | `WFS_EXECUTE_EVENT` | `EventLog` (`Execute`), allow-listed fields only |

---

## 8. Vendor Differences the Model Must Absorb (DN / NCR / Hyosung / GRG / OKI)

These are the five variation points identified in Phase 1 §6.5. The statements below describe how the **model** accommodates them; exact vendor mappings are verified in the Phase 5 spike (**[verify]**).

| Variation point | How the model absorbs it | Affects |
|---|---|---|
| **Recycler representation** (CDM+CIM split vs combined, differing unit types) | `CashRecycler : CashDispenser` with a unified `CashCassette` list and `CassetteType`; adapter merges views | DN, NCR, Hyosung, GRG, OKI |
| **Cash unit statuses and counters** (some report counts, some only status; some report separate reject/retract counts) | `CashLevel` computed when count exists; otherwise `CashState` only and `Capabilities.ReportsCassetteLevels = false` | all, esp. sparse reporters |
| **SIU sensor and door naming/indexing** | Canonical `SensorType`/`DoorType`; vendor profile maps names/indices; unknown sensors become `SensorType.Other` and are surfaced, not dropped | all |
| **Status granularity** (rich vs coarse; extra detail only in extensions) | `DeviceStatus.VendorDetail` plus event type classification; `DeviceState` stays XFS-faithful | DN/NCR richer; others coarser |
| **XFS version differences** (2.x vs 3.x structures) | Version handled in mappers; domain unchanged; `ATM.XfsVersion` recorded | mixed estates |
| **Fraud/tamper signalling** (standard `FraudAttempt`/`PotentialFraud` vs sensor-only vs extension) | Both paths land in `AlarmState`/`DeviceState`; security alert rule unifies them | all |

---

## 9. ATM-Specific Considerations

* **Replenishment is normal behaviour.** Cassette counts that jump up, doors that open, and devices that reset during a visit are expected; the model carries `MaintenanceWindow` and replenishment detection so this noise does not become false alerts, while tamper outside a window remains critical.
* **Counters can be wrong.** Vendors reset or mis-report counters (especially after reboots or recoveries). The model keeps vendor status and computed level separately and flags disagreement.
* **Hardware that is legitimately absent.** Not every ATM has a recycler, SIU tamper sensor or journal printer. `DeviceCapabilities` and `NotSupported` values keep these from dragging health down or raising "no device" alarms.
* **Silent is not faulty.** `ConnectivityState` and `OperationalState` are separate dimensions (§6.1).
* **Late data.** Offline ATMs replay hours of events. Every ordering rule is by event time and every alert carries a `Replayed` flag.
* **Fraud sensitivity.** Fraud/tamper states bypass flap damping and are never auto-suppressed (Phase 1 §10.5).

---

## 10. Risks and Mitigations

| # | Risk | Mitigation |
|---|---|---|
| R1 | Vendor-specific concepts leak into the domain over time | Architecture tests (e.g. NetArchTest) forbid domain references to XFS/vendor namespaces; vendor names only appear as `VendorType` data |
| R2 | Recycler modelled wrongly for one vendor | Contract tests with recorded traces per vendor; the inheritance choice is isolated so it can be switched to composition without touching consumers of `CashDispenser` |
| R3 | `Unknown` states hide gaps | Staleness and "never reported" counters exposed in fleet screens; alert on devices `Unknown` beyond onboarding grace |
| R4 | Anemic model and logic leaking into services | Behaviour lives on aggregates (methods listed in §3.1); services only coordinate |
| R5 | Over-large ATM aggregate under write contention | Aggregate holds only current snapshots; history is in `EventLog`; per-ATM writes are serialized by agent sequencing and optimistic concurrency (row version) |
| R6 | Threshold misconfiguration produces constant false low-cash | `ICashLevelPolicy` with site/denomination overrides, validation of threshold ordering, dry-run in shadow mode |
| R7 | Sensitive data enters through `Attributes` | Allow-listed schema per event type and redaction at the edge (Phase 1 §10.4); domain rejects unknown keys |
| R8 | Health bands change after Phase 12 | Bands are data (`AlgorithmVersion` on `ATMHealth`), not hard-coded in consumers |

---

## 11. Traceability

| Required item | Where defined |
|---|---|
| Entities: ATM, ATMVendor, ATMDevice, CashDispenser, CashRecycler, CardReader, ReceiptPrinter, PINPad, SIU, CashCassette, ATMStatus, DeviceStatus, ATMHealth, Alert, EventLog | §3.1, §3.2, §3.3, §4 |
| Value objects: CashLevel, HealthScore, AlertSeverity | §3.2, §3.3, §4 (plus supporting value objects in §3.4) |
| Enumerations: DeviceState, AlarmState, CashState, VendorType, HealthState | §3.4, §5 |
| UML class diagrams | §3.1–§3.4 |
| No SQL | Deferred to Phase 3 |

**Hand-off to Phase 3 (Database Design):** the aggregates in §2 define table ownership; `ATMStatus`, `ATMHealth` and `DeviceStatus` map to current-state tables; `EventLog` maps to the partitioned `HardwareEvents` table; `Alert` + `AlertHistoryEntry` map to `Alerts` and `AlertHistory`. Two required Phase 3 tables are not domain entities and will be described there as supporting infrastructure: `Heartbeat` (an upserted liveness record) and `Configuration`/`AuditLog` (cross-cutting).

---

## Approval request

1. Please confirm the model, in particular: **`CashRecycler` extends `CashDispenser`**, the **separation of `DeviceState` from derived operational conclusions** (§5.3), and the **provisional health bands** (§5.4).
2. Shall I proceed to **Phase 3 – Database Design** (SQL Server schema, keys, indexes, partitioning, retention, archiving, full scripts, sample data, ER diagram)?

I will not start Phase 3 until you approve.
