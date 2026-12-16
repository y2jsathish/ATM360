# Phase 15E: CIM event decoding

Updated for 0.5.0. Ids and payloads were read from CWA 16926-15:2022 section 7 and the header listing (CIM_SERVICE_OFFSET 1300 + n).

| Id | Name | Class | Decoded | Verified |
|---|---|---|---|---|
| 1301 | SAFEDOOROPEN | service | yes (no payload) | spec |
| 1302 | SAFEDOORCLOSED | service | yes (no payload) | spec |
| 1303 | CASHUNITTHRESHOLD | user | yes: logical number, physical id, status, type, currency, denomination, note count (same null rules as the reader) | spec |
| 1304 | CASHUNITINFOCHANGED | service | yes: as 1303 | spec |
| 1308 | COUNTS_CHANGED | service | yes: count and unit number list | spec |
| 1318 | DEVICEPOSITION | service | only when the payload is the one-word structure with a value 0..2 | **no**: the one 1318 seen on a DN200V had a 3240-byte payload that does not match |

"Spec" means id and layout agree with the specification; none of these has yet been confirmed against a real DN event capture with a known cause (that needs the controlled deposit or replenishment described in the retest plan).

## What is preserved for anything not decoded
An event nobody decodes, or a decodable event whose payload fails validation, becomes a canonical `Unknown` payload with the raw event id, result code, whether a buffer exists, the number of bytes the memory probe confirmed readable (at most 4096 are probed), the reason, and a hex prefix of at most 32 bytes. The prefix stays in the local notification fields; the journal text carries the size and reason only. Every CIM id from 1300 to 1399 gets this treatment. Other classes keep the previous generic Unknown payload.

## Safety
The decoder reads native memory only through the probe-bounded `INativeMemory`: a null, unreadable or short payload is reported, never dereferenced. Decoding is on by default and `Xfs:Events:CimDecoders = false` turns it off. The earlier CDM, IDC, PTR, PIN and SIU class decoders stay opt-in and unverified.
