# ATM360 – Phase 4: XFS Core Framework

| | |
|---|---|
| **Phase** | 4 of 15 – XFS Core Framework |
| **Builds on** | Phases 1 to 3 (approved and merged) |
| **Deliverables** | This document; four libraries under [`src/Xfs/`](../../src/Xfs/) (`XFS.Contracts`, `XFS.Native`, `XFS.Events`, `XFS.Core`); 66 unit tests under [`tests/XFS.Core.Tests/`](../../tests/XFS.Core.Tests/); `ATM360.sln` |
| **Target** | .NET 10 (see decision D1), warnings-as-errors, nullable enabled |
| **Status** | Draft for approval |

## 0. What was verified, and what was not

| Verified here (Linux, .NET 10 SDK) | **Not** verified here |
|---|---|
| All four libraries compile with zero warnings under `TreatWarningsAsErrors`. | **Nothing was run against a real `msxfs.dll`.** The P/Invoke layer, the Win32 message-only window and the x86 build are compile-checked only (they are `[SupportedOSPlatform("windows")]`). |
| 66 unit tests pass and were stable over six consecutive runs. They drive the real `XfsManager`, `XfsSession`, call thread, tracker, dispatcher and decoders against a scriptable fake of `IXfsNativeApi` and a fake message pump. | Behaviour against any vendor's service providers (DN, NCR, Hyosung, GRG, OKI). Vendor simulators are needed; see section 11. |
| Struct sizes and field offsets are asserted with `Marshal.SizeOf` / `Marshal.OffsetOf` (`WFSVERSION` = 520 bytes, `SYSTEMTIME` = 16, `WFSRESULT` offsets match what `XfsResultView` reads). | The four constants marked **[verify]** in section 9 against your installed `xfsapi.h`. |
| Memory discipline: every test that allocates a `WFSRESULT` asserts zero outstanding results and zero double frees at the end. | Behaviour under real load and real driver hangs. |

The tests found **two real bugs** that compiled cleanly, both fixed: `Interlocked.Exchange` on an `ImmutableArray` struct threw on every dispatcher shutdown, and `XfsInput.Pointer` returned a dangling address after `Dispose`.

## 1. Solution structure

```
ATM360.sln
Directory.Build.props         net10.0, nullable, warnings-as-errors, XML docs
Directory.Packages.props      central package versions
src/Xfs/
  XFS.Contracts/   (no dependencies)   public API: interfaces, enums, exceptions, events, XfsResultView, XfsInput
  XFS.Native/      -> Contracts        P/Invoke, structs, safe handle, Win32 message pump, library resolver
  XFS.Events/      -> Contracts        two-priority dispatcher, payload decoder registry
  XFS.Core/        -> all three        manager, session, call thread, tracker, error translator, DI extension
tests/XFS.Core.Tests/                  xUnit, fakes, 66 tests
```

```mermaid
flowchart LR
  subgraph Consumers["Later phases"]
    AD["Phase 5-6: Vendor adapters and device classes"]
    HO["Phase 8: Windows Service host"]
  end
  CORE["XFS.Core<br/>manager, session, watchdog"]
  EVT["XFS.Events<br/>dispatcher, decoders"]
  NAT["XFS.Native<br/>P/Invoke, Win32 pump"]
  CON["XFS.Contracts<br/>interfaces, enums, exceptions"]
  AD --> CON
  HO --> CORE
  CORE --> EVT
  CORE --> NAT
  CORE --> CON
  EVT --> CON
  NAT --> CON
```

**Why this split.** Adapters (Phase 5) depend only on `XFS.Contracts`, so they never reference P/Invoke and can be unit-tested on any machine. `XFS.Native` is the only project that touches `msxfs.dll`. `IXfsNativeApi` is the seam: production uses `XfsNativeApi`, tests use `FakeXfsNativeApi`.

## 2. Architecture decisions

| # | Decision | Reason and consequence |
|---|---|---|
| **D1** | Target **.NET 10**, not .NET 8. | .NET 10 is the current LTS and is what the build tooling here provides. If your estate is pinned to .NET 8, retargeting is a one-line change in `Directory.Build.props`; I used `LibraryImport` and nothing .NET 10 specific in the native layer. |
| **D2** | **Monitoring is read-only by construction.** `WFSAsyncExecute` is implemented (the spec requires it) but refused unless `XfsOptions.EnableExecute` is true **and** `IXfsExecutePolicy` allow-lists the exact (service class, command). Default: off, empty policy. | Phase 1 promised a compile-time gate. A compile-time switch means the binary you test differs from the one you ship, so I replaced it with two runtime gates, both covered by tests (`Execute_is_refused_by_default…`, `Execute_enabled_but_not_allow_listed…`). A refused command never reaches the native layer. |
| **D3** | **One dedicated thread per session** serialises its blocking calls. | XFS service providers are not guaranteed re-entrant per service handle. A dedicated thread also gives a known native thread id, which `WFSCancelBlockingCall` needs. Verified: 30 concurrent callers produce `MaxConcurrentCalls == 1` on one thread. |
| **D4** | **Watchdog on every blocking call**: timeout, then `WFSCancelBlockingCall`, then a cancel grace, then the session is marked **Faulted**, pending requests fail with `XfsServiceHungException` and a `ServiceHung` diagnostic is published. | A hung vendor driver is the most common real-world failure. Without this the call thread, and every caller queued behind it, is lost silently. A faulted session refuses new work immediately instead of queueing behind the hung call. |
| **D5** | **Tracker gate lock** between "async call returned a request id" and "completion message arrived". | The completion can be posted by the provider before `WFSAsyncGetInfo` returns. The lock makes registration atomic with the call, so the completion is never lost (tested: `Completion_that_arrives_before_the_call_returns_is_not_lost`). |
| **D6** | **Results are decoded inside a callback, then freed.** `XfsResultView` is a `ref struct`; decoders take `scoped in XfsResultView`. | A `WFSRESULT` buffer has no length field, so it can only be read safely while the native memory is alive. A ref struct cannot escape the callback, so use-after-free is a compile error. `SafeXfsResultHandle` guarantees `WFSFreeResult` runs exactly once, including when the decoder throws. |
| **D7** | **Two-priority event dispatcher.** System, Service and Diagnostic events are critical and are never dropped silently. User and Execute events are normal: drop-oldest when full, with a periodic `EventsDropped` diagnostic. | A flood of low-value events must not push out a hardware-fault event. Overflow of the critical queue is counted and reported, never hidden. |
| **D8** | **Message-only window pump thread.** | XFS delivers completions and events only by window message. The pump does the minimum (read header, copy, route) and never calls into XFS. |
| **D9** | **Error taxonomy** (section 6) instead of raw codes. | Callers decide retry, alert or give up from the exception type, not from memorising 50 negative numbers. |
| **D10** | **Process isolation is deferred to Phase 8.** The framework is isolation-ready (interfaces are all that cross the boundary) but runs in-process for now. | A faulted driver can corrupt a process. The Phase 8 host will run XFS in a supervised worker so a crash restarts the worker, not the service. Stating it here so it is a conscious deferral, not an omission. |
| **D11** | **Always `ASCII` (`LPSTR`) marshalling** for names and strings. | XFS is an ANSI API. Using `Unicode` would silently pass garbage. |

## 3. Component view

```mermaid
flowchart TB
  APP["Caller (adapter / host)"]
  subgraph Core["XFS.Core"]
    MGR["XfsManager<br/>StartUp, shutdown, routing"]
    SES["XfsSession<br/>state machine, policy, watchdog"]
    CT["XfsCallThread<br/>1 per session"]
    TRK["PendingRequestTracker<br/>requestId to completion"]
    ERR["XfsErrorTranslator"]
  end
  subgraph Nat["XFS.Native"]
    API["IXfsNativeApi<br/>(seam)"]
    PUMP["Win32MessagePump<br/>message-only window"]
    SAFE["SafeXfsResultHandle"]
  end
  subgraph Ev["XFS.Events"]
    DEC["Decoder registry"]
    DSP["XfsEventDispatcher<br/>critical + normal queues"]
  end
  DLL[("msxfs.dll<br/>XFS Manager")]
  APP --> MGR
  MGR --> SES
  SES --> CT
  CT --> API
  SES --> TRK
  SES --> ERR
  API --> DLL
  DLL -. "window messages" .-> PUMP
  PUMP --> MGR
  MGR --> TRK
  MGR --> DEC
  MGR --> DSP
  SES --> SAFE
  DSP --> APP
```

## 4. API coverage

| XFS function | Where | Notes |
|---|---|---|
| `WFSStartUp` | `XfsManager.StartAsync` | Negotiates version (default 2.00 to 3.50). `WFS_ERR_ALREADY_STARTED` is treated as shared: this process does not own `WFSCleanUp`. |
| `WFSOpen` | `XfsManager.OpenSessionAsync` | Uses the manager's app handle; returns an `IXfsSession` with negotiated service and SPI versions. |
| `WFSRegister` / `WFSDeregister` | `IXfsSession.RegisterAsync` / `DeregisterAsync` | Tracks the registered event classes. |
| `WFSGetInfo` | `GetInfoAsync<T>` | Blocking, on the session call thread, with watchdog. |
| `WFSAsyncGetInfo` | `AsyncGetInfoAsync<T>` | Completion arrives by window message; timeout or caller cancellation calls `WFSCancelAsyncRequest`. |
| `WFSAsyncExecute` | `AsyncExecuteAsync<T>` | Gated by D2. |
| `WFSClose` | `CloseAsync` | Idempotent; deregisters first; faulted sessions get a best-effort close. |
| `WFSCleanUp` | `XfsManager.DisposeAsync` | Order: close sessions, destroy app handle, `WFSCleanUp`, stop pump (asserted by `Shutdown_closes_sessions_then_…`). |
| Support | `WFSFreeResult`, `WFSCancelAsyncRequest`, `WFSCancelBlockingCall`, `WFSCreateAppHandle`, `WFSDestroyAppHandle` | Wrapped behind `IXfsNativeApi`. |

## 5. Sequences

### 5.1 Async request with race-free completion

```mermaid
sequenceDiagram
  participant C as Caller
  participant S as XfsSession
  participant T as Tracker
  participant N as msxfs.dll
  participant P as Message pump
  C->>S: AsyncGetInfoAsync(category, decoder)
  S->>S: policy checks, state must be Open
  S->>T: lock gate
  S->>N: WFSAsyncGetInfo (on call thread)
  N-->>S: requestId (completion may already be queued)
  S->>T: Add(requestId, handler) then unlock
  N-->>P: WM_USER+6 with WFSRESULT*
  P->>T: lock gate, find handler
  T->>S: handler(result view)
  S->>S: decode inside callback
  S->>N: WFSFreeResult (always)
  S-->>C: T or typed exception
```

### 5.2 Watchdog and session fault

```mermaid
stateDiagram-v2
  [*] --> Opening
  Opening --> Open: WFSOpen ok
  Opening --> Faulted: hung while opening
  Open --> Open: call ok / call cancelled in time
  Open --> Faulted: cancel ignored beyond grace
  Open --> Closing: CloseAsync
  Faulted --> Closed: best-effort close
  Closing --> Closed
  Closed --> [*]
  note right of Faulted
    pending requests fail with
    XfsServiceHungException,
    ServiceHung diagnostic published,
    new calls refused (Fatal)
  end note
```

### 5.3 Event path

```mermaid
flowchart LR
  SP["Service provider"] -->|"WM_USER+8..11"| PUMP["Pump thread"]
  PUMP --> MGR["Manager.OnWindowMessage<br/>decode payload, copy, FreeResult"]
  MGR --> DSP{"Event class"}
  DSP -->|"System / Service / Diagnostic"| CQ["Critical queue<br/>never silently dropped"]
  DSP -->|"User / Execute"| NQ["Normal queue<br/>drop-oldest + diagnostic"]
  CQ --> LOOP["Dispatch loop<br/>critical first"]
  NQ --> LOOP
  LOOP --> SUB["Sync subscribers<br/>(exceptions isolated)"]
  LOOP --> RDR["Channel readers<br/>(bounded, for slow consumers)"]
```

## 6. Error handling

`XfsErrorTranslator` maps every `WFS_ERR_*` code (0 to -56) and class-specific errors `-(class*100+n)` onto one of six kinds. All exceptions derive from `XfsException` and carry `ResultCode`, `Operation`, `ServiceHandle`, `Kind` and `IsTransient`.

| Kind | Exception | Typical codes | Caller should |
|---|---|---|---|
| Transient | `XfsTransientException` | timeout, device not ready, connection lost | retry with backoff |
| DeviceFault | `XfsDeviceFaultException` | hardware error, class-specific errors | raise an alert; do not retry blindly |
| Configuration | `XfsConfigurationException` | service not found, version too high, invalid logical name | surface as a setup problem |
| Protocol | `XfsProtocolException` | unsupported command or category, invalid data | log; adapter bug or capability mismatch |
| Fatal | `XfsFatalException` | internal error, not started, faulted session | recycle session or worker |
| Cancelled | `XfsCancelledException` | cancelled | expected during shutdown |

Plus `XfsServiceHungException` (watchdog) and `XfsCommandNotAllowedException` (policy). Class-specific codes cannot be named here: each device class defines its own, so Phase 6 supplies the per-class mapping and until then they are DeviceFault with the class and index in the message.

## 7. Thread-safety design

| Resource | Rule |
|---|---|
| Native calls per session | Only the session's call thread; never concurrent (test: `Concurrent_callers_are_serialised…`). |
| `WFSStartUp`, `WFSCleanUp`, app handle | Manager lifecycle, guarded by a single async lock; idempotent. |
| Pump thread | Never calls XFS. Reads the message, routes, frees. If a handler throws, `Faulted` is raised and the pump keeps running. |
| Tracker | One gate lock covering add, remove and the registration race (D5). `FailAll(handle)` on fault or close. |
| Dispatcher | Lock-free enqueue from the pump; single consumer loop; subscriber list is an immutable array swapped atomically. |
| Session state | Interlocked transitions; only valid transitions succeed. |
| Disposal | `DisposeAsync` is idempotent everywhere; shutdown completes even if a session is faulted (tested). |

## 8. Memory management

| Risk | Mitigation |
|---|---|
| Leaked `WFSRESULT` | Every result is wrapped in `SafeXfsResultHandle` or freed in a `finally` in the pump path. Tests assert `OutstandingResults == 0`. |
| Double free | `SafeXfsResultHandle` frees exactly once; the fake counts double frees and tests assert zero. |
| Use after free | Decoding happens only inside the callback through a `ref struct`. |
| Unmanaged input buffers | `XfsInput` owns a zeroed `HGlobal` `SafeBuffer`; `Pointer` returns 0 after dispose. |
| Unknown buffer length | Decoders walk the documented structure; there is no "copy N bytes" API on purpose. |

## 9. Items to confirm against your `xfsapi.h` **[verify]**

I wrote these from the CEN/XFS specification and did not have your SDK headers. Each is isolated so a correction is a one-line change, and layout tests exist to catch drift:

1. **Version range DWORD** packing (low word = lowest, high word = highest): isolated in `XfsVersionRange.ToDword`.
2. **Version word** (low byte major, high byte minor, so 3.10 = 0x0A03): `XfsVersion.ToWord`.
3. **`WM_USER` offsets** for completions and events: `XfsMessageIds`.
4. **`WFSRESULT` layout** (`pack(1)`) and the `WFSVERSION` string field sizes: `NativeStructs`, asserted by `NativeLayoutTests`.

## 10. Vendor considerations for the XFS layer

| Aspect | DN (Diebold Nixdorf) | NCR | Hyosung | GRG | OKI |
|---|---|---|---|---|---|
| XFS Manager | Standard CEN/XFS | Standard, often with NCR APTRA wrappers | Standard | Standard | Standard |
| Logical names | Site-defined (commonly `CDM30`, `IDC30`) | Site-defined | Site-defined | Site-defined | Site-defined |
| Service version range | Provider dependent | Provider dependent | Provider dependent | Provider dependent | Provider dependent |
| Extensions | Vendor-specific `WFS_INF_*` categories and payload fields | Same | Same | Same | Same |

I deliberately keep this table short: **I cannot state per-vendor logical names, supported versions or extension categories from memory with banking-grade confidence**, and inventing them would be worse than leaving them out. What the framework does about it: the version range is negotiated rather than assumed; unknown categories and payload fields are returned as `Protocol` errors, not crashes; the decoder registry lets Phase 5 add vendor-specific payloads per service class and event id; and the `[verify]` list above is the only place where spec reading matters. Phase 5 (Vendor Adapter Framework) is where per-vendor behaviour is captured, ideally from your own service-provider documentation or a lab ATM per vendor.

## 11. Risks and mitigations

| Risk | Impact | Mitigation |
|---|---|---|
| Native layer never exercised on Windows | A layout or calling-convention error found only on first lab run | Layout tests, isolated `[verify]` constants, and a lab acceptance checklist below. |
| Vendor SP hangs on a call | Lost thread, stalled monitoring | D3 and D4: dedicated thread, cancel, fault, diagnostic. A cancelled hang that never returns still leaks that one thread until worker restart (D10). |
| SP posts completion before call returns | Lost completion, caller waits forever | D5 tracker gate, tested. |
| Event storm | Critical events pushed out | D7 priority queues and explicit overflow reporting. |
| Process corruption by a faulty SP | Whole service dies | Deferred to Phase 8 worker isolation (D10). |
| 32-bit service providers | A 64-bit host cannot load them | Phase 8 host must be x86 (or a x86 worker). Noted now so it is not discovered late. |
| Execute misuse | Unwanted dispense or state change on a live ATM | D2 two gates, off by default, allow-list only. |
| Window-message dependency | No message loop means no events | Dedicated pump thread with its own message loop, `Faulted` event on pump failure. |

**Lab acceptance checklist (Windows, one ATM or simulator per vendor):** start and stop 100 times with no leaked handles; `GetInfo` STATUS and CAPABILITIES for each device class; unplug a device during a call and confirm Faulted or Transient as appropriate; trigger a hardware event and confirm it arrives in the critical queue; confirm `WFSCleanUp` runs and the process exits cleanly.

## 12. Deferred to later phases

Per-class STATUS and CAPABILITIES decoders (Phase 5 and 6), vendor adapters and capability negotiation (Phase 5), the worker-process host (Phase 8), and real-device soak testing (Phase 15).

## 13. Approval requested

Approve Phase 4 so I can start **Phase 5 – Vendor Adapter Framework**. If you want .NET 8 instead of .NET 10 (D1), or want the version-word and range encodings checked first, say so and I will do that before moving on.
