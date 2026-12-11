# Event framework completion (Workstream 2)

Date: 2026-12-11. Project: `XFS.Events` (`src/Xfs/XFS.Events`, namespace `Atm360.Xfs.Events.Decoding`). **Nothing here was compiled or run** (no .NET SDK or Windows in the sandbox); CI on the PR is the only check, and no machine capture was used.

## What was found

`XfsEventDecoderRegistry` and the dispatcher already existed, but **no decoder was registered anywhere in the repository**. Every event the Agent received reached the device layer with a null payload, and `NotificationTranslator` only used the event id and class. The Agent could therefore say "a CDM service event 305 happened", never what it carried. The old comment said the Phase 5 mappers would register decoders; none did.

## What was added

| Piece | Project / file | Class | Purpose |
|---|---|---|---|
| Decoder contract | `XFS.Events/Decoding/EventDecoding.cs` | `IEventDecoder`, `XfsEventDescriptor`, `CanonicalPayload` | Raw event, then vendor decoder, then canonical payload (flat name plus string fields). |
| Table decoders | same | `TableEventDecoder` | One table per class: event id, name, how to read the fields. Null buffer gives empty fields, never a read of address 0. |
| Registration | same | `EventDecoderRegistration.Register`, `RegisterUnknownEventHandler` | Puts a decoder into the existing registry; events nobody decodes become an explicit `Unknown` payload (event id, result code, has-buffer), not nothing. |
| System decoder | `Decoding/StandardDecoders.cs` | `SystemEventDecoder` | WFS_SYSE_* for every class: DeviceStatus (WFSDEVSTATUS), Hardware/Software/User error (WFSHWERROR), others without fields. Ids are the ones already in `XfsSystemEventIds`. |
| Class decoders | same | `IdcEventDecoder`, `CdmEventDecoder`, `PtrEventDecoder`, `PinEventDecoder`, `SiuEventDecoder` | Names and first-field payloads for the common events. **Every entry is flagged unverified.** |
| Canonical event and replay | `Decoding/CanonicalEvents.cs` | `CanonicalEvent`, `CanonicalEventLog` | `CanonicalEvent.From(XfsEvent)`; JSON-lines write and read of a capture, bad lines reported and skipped. |
| Certification support | `StandardEventDecoders.Unverified()` | | Lists every decoder entry not yet verified, for the certification report. |
| Agent wiring | `ATM.Agent.Hosting/Composition.cs` | `AddAtm360Agent` | System decoder and Unknown handler always on; class decoders only when `Xfs:Events:ClassDecoders` is `true`. |
| Tests | `tests/XFS.Core.Tests/EventDecoderTests.cs` | | System decoding for several classes, Unknown payload, null buffer, class decoders off by default, no duplicate keys, replay round trip with a bad line. |

## What is deliberately not claimed

- **The numeric ids of the class events (IDC 2xx, CDM 3xx, PTR 1xx, PIN 4xx, SIU 8xx) were written from memory of the CEN/XFS 3.x headers and were not checked.** I tried to read the headers from the CWA PDFs and could not retrieve the header sections. A wrong id gives a wrong label (or an `Unknown`), so these decoders are off by default and each entry carries `VerifiedAgainstSpec = false`. Do not turn `Xfs:Events:ClassDecoders` on in production until the table has been compared with the header of the release the machine runs and with a capture from a real machine.
- Payload layouts are decoded only for the first one to three fields of each event. The spec structures are larger; extending them needs the verified header.
- These are message numbers versus event ids: the DN `+20..+23` window message numbers (`XfsEventMessageMap`) are a different thing and are already handled by the profile (M5). Event ids here are the ids inside the WFSRESULT.
- Per-vendor decoder overrides (a vendor that adds events) are not implemented: add a decoder that registers extra ids, or extend the profile. No NCR/Hyosung/GRG/OKI capture exists.
- The dispatcher's critical-queue and failure counters are unchanged.

## How to verify (lab, DN200V first)

1. Run the Explorer or Agent with `ATM360` logging, capture events for each device class (open and close the safe door, insert and remove a card, a cash dispense on a test unit) and write them with `CanonicalEventLog`.
2. Compare the captured ids with `StandardEventDecoders.ClassDecoders` and the specification header. Fix ids, set `VerifiedAgainstSpec = true` per entry, and keep the capture as a replay fixture under `tests/`.
3. Only then set `Xfs:Events:ClassDecoders=true` on the pilot machine.

## Recommendations still open

| # | Project | File | Class | Change | Reason | Effort (days) |
|---|---|---|---|---|---|---|
| E1 | XFS.Events | `Decoding/StandardDecoders.cs` | class decoders | Verify ids and payload layouts against the 3.x headers and a DN200V capture; flip the flags | Today unverified | 2 |
| E2 | ATM.Devices.Xfs | `NotificationTranslator.cs` | `Translate` | Put the canonical payload name and fields into `DeviceNotification.Detail` when present | Event detail then reaches the journal and alerts | 1 |
| E3 | XFS.Events | new `ReplayEventSource.cs` | `ReplayEventSource` | Feed a `CanonicalEventLog` capture into the dispatcher as an `IXfsEventSource` for certification runs | Hardware-free replay through the real pipeline | 1.5 |
| E4 | ATM360.VendorCertification | rule runner | new rule | Fail certification when a profile enables class decoders while `Unverified()` is non-empty | Stops unverified ids reaching production | 1 |
| E5 | XFS.Events | `Decoding/` | per-vendor decoders | Add vendor extra events once captures exist (NCR, Hyosung first) | No vendor evidence yet | 2 per vendor |
