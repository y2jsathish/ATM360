# Phase 15E: CIM event decoding

**Decoders implemented: none.** No CIM event identifier is confirmed against the CEN/XFS headers or vendor documentation available to this project, and the brief forbids guessing ids from observed numbers.

## What is preserved today (existing behaviour, unchanged)
Every event with no decoder becomes a canonical payload named `Unknown` carrying the event class, raw id, service handle and timestamp, and the raw payload bytes in the journal. `CanonicalEvent.Decoded = false` marks it. This is the `DecodeStatus = Unknown` case.

## Observed on the DN200V (not identified)
| Service | Class | Raw id | When it was seen | Status |
|---|---|---|---|---|
| `DN_CimRm4V` | Service | 1301 | safe door opened (field capture) | Unknown |
| `DN_CimRm4V` | Service | 1302 | safe door closed | Unknown |
| `DN_CimRm4V` | Service | 1318 | during cash handling; 3240-byte payload with embedded pointers | Unknown |
| `DN_CimRm4V` | System | 4 | `WFS_SYSE_DEVICE_STATUS`, already decoded by the system decoder | Decoded |

The same offsets appear on `DN_CdmRm4V` (301, 302, 319). Note that CIM ids 1301 and 1302 coincide with the status category number 1301; this is a coincidence of the class-times-100 numbering and proves nothing about what the events mean.

## What changed
Service events already requested one coalesced, read-only status read (unchanged). User events from a cash device now do too. This does not depend on the id being decoded, so a counter change that comes with an undecoded event is still captured by the next read and published as `CashUnitChanged`.

## To implement real decoders
Provide the DN `XFSCIM.H` (or equivalent) with the service, user and execute event ids and their payload structures for XFS 3.50. Then add a `CimEventDecoder` through the DN vendor profile, mark entries verified only after a capture agrees, and register it behind the existing opt-in `Xfs:Events:ClassDecoders` setting.
