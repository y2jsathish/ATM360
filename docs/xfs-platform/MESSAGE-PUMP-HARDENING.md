# Message pump hardening (Workstream 3)

Date: 2026-12-11. Projects: `XFS.Native` (`ResilientMessagePump`, `IXfsPumpSelfTest`, `IXfsPumpDiagnostics`), `ATM.Agent.Hosting` (`Composition`). **Not compiled or run** (no .NET SDK, no Windows in the sandbox). The unit tests use scripted fake pumps; the real `Win32MessagePump` window, loop and self-test were not exercised by this change, and nothing was run on a DN200V.

## State before

`Win32MessagePump` already had a message-only (HWND_MESSAGE) mode, a hidden top-level mode (chosen by the vendor profile through `Capabilities.EventWindowTopLevel`), a private-message `SelfTest` and per-message-id counters. Nothing called `SelfTest` or read the counters, and there was no fallback: if the message-only window could not be created, or the window did not work, the Agent failed to start the XFS manager.

## Architecture

```
AddAtm360Agent
   profile.Capabilities.EventWindowTopLevel
        |
        v
ResilientMessagePump(create, requireTopLevel)          implements IXfsMessagePump (what XfsManager sees)
   order: requireTopLevel ? [TopLevelHidden] : [MessageOnly, TopLevelHidden]
   for each mode:
      pump = create(mode == MessageOnly)               a Win32MessagePump (unstarted)
      Start(handler)        -> window exists, loop thread running      (startup validation)
      SelfTest(2 s)         -> window handled a private message        (event loop verification)
      ok  -> accept, keep Attempts and Health
      bad -> Dispose, record the attempt, try the next mode
   none ok -> InvalidOperationException naming every attempt
```

- **Primary** is the message-only window. **Fallback** is a hidden top-level window.
- **No fallback in the other direction.** When the profile says the manager needs a top-level window (DN, per the profile), only a top-level window is tried. Falling back to message-only there would start cleanly and then never receive an event, which is worse than failing loudly.
- **Self-test** proves the window and loop work. It does not prove the XFS manager posts to the window.
- **Registration verification** is done with evidence, not a guess: `PumpHealth.MessagesSeen` is the sum of the pump's per-message counters (completions and events, handled or not). Zero while devices are open and polled means the manager is not posting to this window. `Health()` also lists every start attempt with its failure text, so a fallback is visible in logs and status.

## Failure recovery model

| Failure | Detected by | Result |
|---|---|---|
| Window class or window creation fails | exception from `Start` | that mode is disposed, the next is tried; all failed: start throws with every reason, the Agent reports XFS not started (as before) |
| Window created, loop does not run | `SelfTest` false | same |
| Handler throws on the pump thread | existing `Faulted` event | forwarded; `XfsManager` publishes a `MessagePumpFaulted` diagnostic (unchanged) |
| Manager never posts to the window | `Health().MessagesSeen == 0` after devices open | **reported only**; see S2 below, no automatic switch at run time |
| Pump thread dies after start | `IsRunning` false | unchanged: existing health and diagnostics |

## Not done, and why

- **No run-time switch** from message-only to top-level when a started window receives nothing. A switch changes the window handle, and every open session registered with the old handle (`WFSRegister`) would have to be re-registered; `XfsManager` has no such path and adding one is a change to the XFS Platform, which was out of scope. This is item S2.
- `PumpHealth` is not yet surfaced in the Agent status or the heartbeat (S1).
- Real-window behaviour (HWND_MESSAGE versus top-level on a DN200V, a service session without a desktop) has not been tested.

## Recommendations

| # | Project | File | Class | Change | Reason | Effort (days) |
|---|---|---|---|---|---|---|
| S1 | ATM.Agent.Hosting | `Status.cs`, `Lifecycle.cs` | `AgentStatusProvider`, `AgentLifecycleService` | Log `Health()` at start (mode, attempts) and add mode and `MessagesSeen` to the status | Makes a fallback and a silent manager visible | 0.5 |
| S2 | XFS.Core | `XfsManager.cs`, `XfsSession.cs` | `XfsManager` | Optional: when no message arrives within a window after the first open, create a top-level window and re-register sessions | Run-time recovery. Touches the XFS Platform, so needs your go-ahead | 3 |
| S3 | XFS.Native | new `Win32MessagePumpIntegrationTests` (Windows only) | n/a | Real window tests: create, self-test, post and receive, dispose twice, run as a service account | Only fakes are tested today | 1.5 |
| S4 | tests/XFS.Core.Tests | `ResilientMessagePumpTests.cs` | n/a | Add a test that `XfsManager.StartAsync` surfaces the aggregated failure text | Closes the loop from pump failure to the Agent log | 0.5 |
