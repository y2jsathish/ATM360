# ATM360 – Phase 7: Event Processing Engine

| | |
|---|---|
| **Phase** | 7 of 15 – Event Processing Engine |
| **Builds on** | Phases 1 to 6 (approved and merged) |
| **Deliverables** | This document; library [`src/Events/ATM.EventProcessing.Core`](../../src/Events/ATM.EventProcessing.Core/); 90 unit tests in [`tests/ATM.EventProcessing.Tests/`](../../tests/ATM.EventProcessing.Tests/); a small hook in Phases 5 and 6 (section 2) |
| **Target** | .NET 10, warnings-as-errors, nullable enabled |
| **Status** | Draft for approval |

## 0. What was verified, and what was not

| Verified here (Linux, .NET 10 SDK) | **Not** verified here |
|---|---|
| Compiles with zero warnings. 90 new tests pass (the 89 before a late flush fix were green over ten consecutive runs, the suite was re-run after it). With Phases 4 to 6 the solution has 423 passing tests (66 + 145 + 122 + 90). | **No real device, service provider or Windows host.** Events come from the Phase 4 and 5 code, which has the same limits. |
| Every stage in isolation: sanitiser (including card-number redaction), classifier and catalogue, queue priority and overflow, dedup windows and summaries, filter rules and the high-severity guard, the three correlation rules. | The meaning of individual Service, User and Execute event ids. They are classified by kind only (section 4); no id table was invented. |
| The file journal on a Linux file system: round trip of every field, restart, a torn final line, a corrupt final line, segment roll, indexed seek, retention by age and by size. | The file journal on an ATM's disk: real `fsync` behaviour, antivirus interference, power loss, disk-full. Tests cut the file by hand, which models a crash but is not a power-loss test. |
| Catch-up replay is exact while a second thread publishes 3,000 events: no gap, no duplicate, in order. | Throughput under a real fault storm. Tests are functional, not a load test (Phase 15). |
| Processor end to end: priority order, gap-free sequences, a failing journal, a throwing stage, drop reporting, idle-tick flushing, drain on stop, DI wiring, and one device notification travelling through DI to a bus reader. | Integration with the Phase 8 service host and the SQL writer; neither exists yet. |

## 1. Components and flow

```mermaid
flowchart LR
    subgraph Device["Device layer (Phases 4-6)"]
        D1["Device notifications<br/>System / Service / Execute / User"]
        D2["Monitoring conclusions<br/>conditions, link, health, ATM state"]
    end
    D1 -->|IDeviceNotificationSink| ING["EventIngestor<br/>classify + sanitise"]
    D2 -->|cache and tracker changes| SRC["MonitoringEventSource<br/>derived Agent events"]
    ING --> Q["EventQueue<br/>two priorities, bounded"]
    SRC --> Q
    Q --> P["EventProcessor<br/>one consumer thread"]
    P --> DD["Deduplicator"]
    DD --> F["Filter<br/>+ severity guard"]
    F --> C["Correlation engine<br/>episode, cascade, recurrence"]
    C --> J[("Event journal<br/>assigns sequence")]
    J --> B["EventBus"]
    B --> S1["Subscribers<br/>push, isolated"]
    B --> S2["Readers<br/>pull, bounded"]
    J --> R["Replay service<br/>and catch-up readers"]
```

Everything left of the queue runs on the XFS dispatcher or monitoring threads and only classifies, sanitises and enqueues. Everything right of it runs on **one** thread. That single consumer is what makes ordering, deduplication and sequence assignment simple and correct: there is nothing to lock between stages.

`AddAtm360EventProcessing(configure)` registers all of it. Call it **before** `AddAtm360Monitoring` so the engine starts first and sees the initial device registrations. It needs the monitoring registrations for `IDeviceStateReader` and `IAtmStateReader`. The journal is in memory unless `JournalDirectory` is set, in which case it is the durable file journal.

## 2. What changed in earlier phases

Two small, additive changes, both covered by tests:

* **Phase 5.** `DeviceNotification` gained `DeviceTimestampLocal` (the service provider's timestamp, which the Phase 4 event already carried but the translation dropped), and a new interface `IDeviceNotificationSink`.
* **Phase 6.** `DeviceMonitoringService` and `DeviceSupervisor` accept optional sinks and hand **every** notification to them, including User and Execute events that never trigger a status read. A throwing sink is caught and logged; it cannot affect monitoring. This is how events enter the engine without the monitoring code knowing the engine exists.

## 3. The event model

`AtmEvent` is shaped to fit `evt.HardwareEvents` from Phase 3, so the SQL writer later is a straight mapping rather than a redesign.

| Phase 3 column | `AtmEvent` | Note |
|---|---|---|
| `OccurredUtc` | `OccurredUtc` | Our clock when the event was observed. Never rewritten (Phase 3 decision 3). |
| `AtmId` | `AtmId` | From the device descriptor; falls back to the device id. |
| `AgentSequence` | `Sequence` | Assigned by the journal at append. Strictly increasing and gap free. |
| `EventId` | `EventId` | Version 7 GUID, so ids sort roughly by time. Idempotency key for the writer. |
| `DeviceId`, `VendorType` | `DeviceId`, `Vendor` | |
| `EventClass` | `EventClass` | 0 Unknown, 1 System, 2 Service, 3 Execute, 4 User, 5 Agent. |
| `EventType` | `EventType` | At most 64 characters. Names are constants in `EventTypes`. |
| `Severity` (1 to 5) | `Severity` | `SeverityValue` gives the stored number. Same provisional scale as Phase 6. |
| `DeviceState` | `DeviceState` | Set on events derived from monitoring state. |
| `DeviceTimeUtc` | `DeviceTimeLocal` | Kept raw and in ATM local time. Converting needs the ATM's time zone, which is the server's job. |
| `Replayed` | `IsReplay` | True on copies read back from the journal. |
| `CorrelationKey` | `CorrelationKey` | At most 64 characters. |
| `Attributes` (JSON, 2000) | `Attributes` | Allow-listed and size-limited, see below. |
| not stored | `RootEventId`, `RawEventId` | `RawEventId` is also written to the attributes; `RootEventId` is in the journal and is a candidate column for a later migration. |

**Attributes are the last line of defence against card data.** Keys must be on an allow list and must not contain `pan`, `pin`, `track`, `cvv`, `cvc`, `key`, `secret`, `password`, `token` or `card`, even if someone allow-lists them. Values are cut to 200 characters, any run of 13 to 19 digits (spaces and dashes allowed) that passes the Luhn check is replaced with `[redacted-pan]`, and the set is trimmed so the JSON never exceeds the column. Nothing in the XFS layer is expected to put card data in an event; this exists so that a future mistake cannot reach the store.

Event classes for what the engine produces itself: derived monitoring events (`ConditionRaised`, `ConditionCleared`, `LinkChanged`, `HealthBandChanged`, `AtmStateChanged`) and pipeline events about other events (`EventsSuppressed`, `EventsDropped`, `CascadeDetected`, `RecurringFault`) are all class **Agent**. The second group is "meta": it is never deduplicated and never correlated again, so a summary cannot generate more summaries.

## 4. Classification: System, Service, Execute, User

| Source | Class | Type | Severity |
|---|---|---|---|
| Device status changed | System | `DeviceStatusChanged` | Info |
| Hardware error | System | `HardwareError` | Major |
| Software error | System | `SoftwareError` | Major |
| User error | System | `UserError` | Warning |
| Version error | System | `VersionError` | Minor |
| Fraud attempt | System | `FraudAttempt` | Critical |
| Lock requested | System | `LockRequested` | Info |
| Application disconnected | System | `ApplicationDisconnected` | Major |
| Message undeliverable | System | `MessageUndeliverable` | Minor |
| Unknown system event id | System | `SystemEvent` | Warning (never discarded) |
| Service event | Service | `ServiceEvent` | Info |
| User event | User | `UserEvent` | Info |
| Execute event | Execute | `ExecuteEvent` | Info |
| Link diagnostic (framework lost trust in the link) | Agent | `LinkDiagnostic` | Major |

**What I did not do.** The ids inside Service, User and Execute events are specific to each device class (for example the cash unit threshold event of a dispenser), and I do not have your headers. Rather than invent a table, these events are classified by kind with the raw id preserved in `RawEventId` and in the attributes. `EventProcessingOptions.Catalog` lets a site map a specific (class, raw id, device class) to a type name and severity once it has been confirmed in the lab. This is the same approach as the `[verify]` constants in Phase 5.

**Derived events.** `MonitoringEventSource` turns Phase 6 changes into Agent events so the journal tells one story: what the device said, then what ATM360 concluded. Raised conditions take the severity of the finding that caused them. A link going Unreachable or Misconfigured is Major, Recovering is Warning. A health band falling to Critical is Major. An ATM leaving service is Critical; an ATM state that did not change produces nothing.

## 5. The pipeline

```mermaid
sequenceDiagram
    participant Dev as Device thread
    participant Ing as EventIngestor
    participant Q as EventQueue
    participant Proc as EventProcessor
    participant Ded as Deduplicator
    participant Fil as Filter
    participant Cor as Correlation
    participant Jrn as Journal
    participant Bus as EventBus
    Dev->>Ing: OnNotification
    Ing->>Q: Submit (never blocks)
    Q->>Proc: next event, critical first
    Proc->>Ded: Admit?
    Ded-->>Proc: forward, or count and suppress
    Proc->>Fil: Passes?
    Fil-->>Proc: include / exclude (guard)
    Proc->>Cor: Correlate
    Cor-->>Proc: key, root, derived events
    Proc->>Jrn: Append
    Jrn-->>Proc: stamped with sequence
    Proc->>Bus: Publish
    Bus-->>Bus: subscribers and readers
```

**Order matters, and was chosen deliberately.**

1. **Deduplicate first**, so a storm costs one dictionary lookup per event and never reaches the correlation state.
2. **Filter second**, so an excluded event does not open an episode or count towards recurrence.
3. **Correlate**, which may add derived events after the event itself.
4. **Journal**, which assigns the sequence. Assigning it here, at the one point everything passes through, is what makes it gap free. If the sequence were assigned earlier, dropped or filtered events would leave holes and a consumer could not tell a hole from a loss.
5. **Publish** only what is already journaled, so anything a subscriber sees can be replayed.

**Events excluded by the filter or suppressed by dedup are not journaled**, and are counted. Dedup's summary event records how many were hidden. That is a deliberate trade for disk space on an ATM, and it is the reason the high-severity guard exists.

### 5.1 Queue

Two bounded queues, one for events at Minor and above (default) and one for the rest. The critical queue is always served first and has its own capacity, so a flood of routine events can never push a fault out. Both drop the **oldest** entry when full, because memory on an ATM must stay bounded, but the drops are counted per queue and reported as one `EventsDropped` event in the stream (Major if any critical event was lost). A loss is therefore visible to the operator and to replay consumers. The queue never blocks the caller: the XFS dispatcher thread must not wait on us.

### 5.2 Deduplication

Key: ATM, device, event class, type, raw id **and severity**. Severity is in the key so an escalation is never hidden behind an earlier, milder copy. The first event passes immediately, so dedup adds no latency. Repeats within the window (default 2 s, sliding) are counted. When the burst ends, either on the next event or on the idle tick, one `EventsSuppressed` event records the count (Warning from 10, else Info). The table is a bounded LRU; evicting a key with a pending count emits its summary first, so a count is never lost silently. Dedup runs on event time, not wall time, so it behaves identically when events are replayed.

### 5.3 Filtering

Ordered rules, first match wins, each rule an AND of optional conditions (class, type, device class, ATM, severity range). The default configuration drops User-class events at Info, which are routine card-reader traffic. **A guard sits above the configuration:** an event at Major or above cannot be excluded unless the site has set `AllowExcludingHighSeverity`. A mistyped rule must not be able to hide a hardware fault or a fraud attempt. The override is counted (`FilterGuardOverrides`), so the mistake shows up.

### 5.4 Correlation

Three rules, pluggable through `ICorrelationRule`, run in order.

| Rule | What it does | What it does **not** claim |
|---|---|---|
| **Episode** | A Warning-or-worse event on a device opens an episode with a key (`ep:<device>:<id>`). Any later event on that device within 30 s, including the recovery, joins it. | Nothing about cause. |
| **Cascade** | A Major-or-worse event on a **different** device within 10 s of an ATM's first one is grouped under the first event's key and points at it through `RootEventId`. One `CascadeDetected` event is published per cascade. | That the first event caused the others. It groups; Phase 11 decides what to do with the group. |
| **Recurrence** | Three events of the same device, type and condition at Minor or above within an hour publish one `RecurringFault` (Warning), then stay quiet for a cooldown. | Flapping versus wear; that is for the analytics phase. |

All three keep small bounded state and release it on the idle tick.

## 6. The journal

`IEventJournal` appends (assigning the sequence), reads pages by sequence, applies retention and flushes. A consumer only ever needs to remember the last sequence it handled.

**`InMemoryEventJournal`** is a bounded list. It loses everything on restart and the sequence starts again at 1, so it is for tests and for an agent that forwards events elsewhere immediately. It is **not** a production default for an agent that must survive restarts.

**`FileEventJournal`** is append-only JSON lines in segment files named by their first sequence.

* Each append is written to the operating system at once, so it survives a process crash, and `fsync`ed at most once per `JournalFsyncInterval` (default 1 s), on an append that is due or on the processor's idle tick, so a quiet period does not leave the last events unsynced. A power cut can therefore lose up to that interval of events. For an ATM, which does lose power, that is the honest limit of this design; a shorter interval costs disk writes.
* On open, the last segment is scanned. A torn final line (power cut mid-write) or a corrupt final line is truncated, the sequence continues from the last intact event, and nothing before it is lost. A corrupt line in an older segment is logged and the events after it in that segment are unavailable; they are not guessed at.
* A sparse index (every 256 events) makes a paged read a seek rather than a scan.
* Segments roll at 16 MB. Retention deletes closed segments older than seven days, or the oldest first when the total exceeds 1 GB. **The active segment is never deleted.** A reader that asks for something already trimmed is told so (`HasGap`), never silently skipped ahead.

The on-disk record is a separate type from `AtmEvent`, so the file format changes only on purpose.

## 7. The bus, readers and catch-up

`EventBus` publishes journaled events to two kinds of consumers.

* **Subscribers** are push callbacks (`Subscribe(filter, handler)` or plain `IObservable`). They run on the publisher's thread, so they must be short. A throwing subscriber is caught, counted and does not affect the others or the pipeline (Observer pattern with isolation, as in Phases 4 and 6).
* **Readers** are pull-based and bounded (`OpenReader`). A consumer that falls behind loses its **oldest** buffered events and sees a `Dropped` count. This is the right shape for a SignalR hub or the SQL writer in later phases: a slow web client must not hold up the engine.

**Gap-free catch-up.** A dashboard that connects late, or a client that reconnects, must get history and then live events with nothing missing and nothing twice. `OpenReaderWithReplay(filter, afterSequence)` does this:

```mermaid
sequenceDiagram
    participant Pub as Publisher (processor)
    participant Bus as EventBus lock
    participant Rdr as New reader
    participant Jrn as Journal
    Pub->>Jrn: Append (sequence n)
    Note over Bus: registration and publish share one lock
    Rdr->>Bus: open with replay after k
    Bus->>Jrn: read LastSequence = cutoff c
    Bus->>Bus: register reader, live buffering starts
    Pub->>Bus: Publish (n greater than c)
    Bus-->>Rdr: buffered for later
    Rdr->>Jrn: read pages k+1 to c, flagged IsReplay
    Rdr->>Rdr: then serve buffered events above c
```

Because an event is always journaled before it is published, and registration reads the cutoff under the same lock that publishing takes, every event is either at or below the cutoff (and comes from the journal) or above it (and comes from the live buffer), never both and never neither. A test publishes 3,000 events from another thread while a reader catches up from sequence 0 and checks the exact sequence. History is read lazily, page by page, at the consumer's pace, so a slow consumer applies back-pressure to its own replay rather than to the engine. If the journal no longer holds the requested start, the reader sets `ReplayGap` and continues from what exists.

## 8. Replay

`IEventReplayService` re-reads the journal for batch work: rebuilding a read model, re-running a failed SQL write, re-evaluating alert rules after a rule change. It offers a stream (`ReadAsync`) and a handler form (`ReplayAsync`) with an optional upper bound, and reports the count, the last sequence and whether the start was trimmed. Replayed copies carry `IsReplay = true` so an alert engine can avoid paging again for a fault it already handled. **Replay never touches the live bus.**

## 9. Architecture decisions

| # | Decision | Why |
|---|---|---|
| 1 | One consumer thread for all stages | Ordering, sequence assignment and dedup need no locks. A single thread is far above the rate of one ATM. |
| 2 | Sequence assigned by the journal | Gap free by construction; consumers can tell loss from absence. |
| 3 | The queue drops the oldest, counts, and reports | Bounded memory is non-negotiable on an ATM, but a loss must be visible. |
| 4 | Severity in the dedup key | An escalation must never hide behind a milder copy. |
| 5 | High-severity guard in the filter | Configuration mistakes must not hide faults. |
| 6 | Cascade groups, it does not blame | Causation needs device knowledge I do not have. Grouping already stops alert floods. |
| 7 | Readers are pull-based and drop-oldest | A slow consumer cannot stall the engine; the loss is counted. |
| 8 | Publish only what is journaled | Everything a subscriber saw can be replayed. |
| 9 | The device layer sees only a sink interface | Phases 5 and 6 do not depend on this phase. |
| 10 | Event time as the clock in the pipeline | Deterministic tests and identical behaviour on replay. |

## 10. DN, NCR, Hyosung, GRG, OKI

The pipeline is vendor-neutral. It consumes the Phase 5 notification and has no vendor branch. `Vendor` is recorded on each event for filtering and reporting. What I cannot state without your headers and a device in the lab is which vendor-specific Service or Execute event ids matter; the `Catalog` option is where those are added as data once confirmed, with no code change. Vendors differ most in how chatty their providers are (some repeat a status notification on every poll); dedup and the Info-level User filter are the controls for that, and their windows are configurable.

## 11. ATM-specific considerations

* **Never block the dispatcher.** Ingestion only classifies, sanitises and enqueues; a full queue drops the oldest rather than waiting.
* **Faults beat noise.** Separate critical queue, severity in the dedup key and the filter guard each protect the events that matter.
* **Power loss is normal.** The file journal survives a crash and bounds loss on power cut to the fsync interval; a torn tail is repaired at start.
* **Disk is small.** Dedup, the default filter, segment retention by age and by size, and a 2,000-character attribute limit keep the footprint predictable.
* **No card data.** The sanitiser enforces it at the last point before storage.
* **Restart safety.** With the file journal the sequence continues across restarts. Consumers resume by sequence.
* **Clock changes.** `OccurredUtc` is our clock and is never rewritten; the device's own time is kept raw beside it.

## 12. Risks and mitigations

| Risk | Impact | Mitigation |
|---|---|---|
| Journal write fails (disk full or locked) | That event is lost; it is counted (`JournalFailures`) and logged | Size and age retention keep the disk bounded; a disk-space health check belongs in Phase 8. I chose not to buffer further in memory, to keep memory bounded. |
| Power cut | Up to one fsync interval of events lost | Configurable; the file journal repairs a torn tail on restart. |
| Using the in-memory journal in production | Events and sequence lost on restart, so sequences can repeat | Documented; the file journal is selected by setting a directory. The Phase 3 key includes `OccurredUtc`, so a repeat would not silently overwrite. |
| Event storm | Memory and disk | Bounded queues, dedup, drop and report. |
| A consumer cannot keep up | Lost live events for that consumer | Bounded reader with a `Dropped` count, and catch-up by sequence on reconnect. |
| Misconfigured filter hides faults | Blind spot | Guard on Major and above, counted overrides. |
| Cascade grouping is wrong for a site | Misleading grouping | It is metadata only; windows are configurable and the rule is replaceable. |
| Wrong Service or User event meaning | Wrong type or severity | Not decoded until confirmed; raw id is always kept. |
| `EventsDropped` is not tied to a real ATM | Odd `AtmId` | It carries the agent id (machine name by default, settable). |
| One consumer thread stalls | Everything stops | Every event is wrapped in a handler that counts and skips a poison event; Phase 8 adds a processor heartbeat to the health checks. |

## 13. Deferred to later phases

SQL persistence of the journal into `evt.HardwareEvents` (Phases 8 and 9, using `EventId` for idempotency and the sequence as a checkpoint); the SignalR hub and REST history endpoints on top of readers and replay (Phase 9); the Windows Service host, heartbeat and a processor health check (Phase 8); alert rules, severity matrix and escalation (Phase 11); class-specific Service and Execute event decoding, once confirmed against your headers (a data change through the catalogue); predictive use of recurrence data (Phase 14).

## 14. Approval requested

Approve Phase 7 so I can start **Phase 8 – Windows Service** (worker services, configuration, install, health checks, heartbeat, auto-reconnect and resilience). The largest open risk is unchanged: the XFS constants from Phase 5 section 9. If you can send the CEN/XFS headers or sample captures from one of your target ATMs, I can turn the lab checklists and the event catalogue into real fixtures.
