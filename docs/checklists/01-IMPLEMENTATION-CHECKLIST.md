# Implementation checklist

What has been built and what is still to prove. Updated for phases 9C, 15A, 15B and 15C.

How to read the marks: **[x]** is verified in this repository (the evidence column names the test or file). **[ ]** is open: it needs a lab, a customer system or a person's decision, and nobody has done it.

## Code

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | All projects are in `ATM360.sln` and the solution builds with warnings as errors | `dotnet build ATM360.sln` |
| [x] | Status projection engine (device and ATM state, heartbeat expiry, aggregation, history) | `ATM360.StatusProjection`, 41 unit tests, 9 SQL tests |
| [x] | SignalR backplane switch, registry, presence, scoped subscriptions, alert channels | `ATM.Api.Tests` LiveScaleTests |
| [x] | RabbitMQ relay with broker-restart recovery | Tested against a real RabbitMQ 3.13 |
| [x] | Vendor certification framework (catalogue, matrices, evaluator, reports) | `ATM360.VendorCertification.Tests` (32) |
| [x] | XFS simulator (devices, faults, scenarios, fleet, REST, dashboard) | `ATM360.XfsSimulator.Tests` (46) and 6 SQL integration tests |
| [ ] | WPF dashboard re-renders on the `AtmStatusChanged` push (the event is delivered to the client; pages do not use it yet) | Open: dashboard work |
| [ ] | WPF simulator shell (a browser dashboard was built instead) | Open: only if wanted |

## Database

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | Scripts 15, 16 and 17 apply to a fresh database and re-run cleanly; `99_Validate` is clean | Fresh-database builds during each phase |
| [x] | Grants follow the three-role model (ingest, api, worker); no table write added for the worker beyond the procedures | Role tests in `ATM.Api.Tests` |
| [ ] | Scripts applied to the customer's staging database | Owner: DBA |

## Tests

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | Full solution passes (about 1,100 tests) | Last full run on the Phase 15C branch |
| [x] | OpenAPI contract snapshot is current and additive only | `docs/api/openapi.v1.json` test |
| [ ] | Redis delivery between two real nodes | Not testable here (no Redis image reachable). Procedure in the 15A design doc, section 8 |
| [ ] | Azure SignalR Service | Needs an Azure account |
| [ ] | PowerShell scripts (`deploy/windows`, `deploy/live`, `vendor-lab/scripts`) | No PowerShell in the build environment |

## Documentation

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | Deployment guide with the remediation addendum | `PHASE-15-DEPLOYMENT-GUIDE.md`, section 18 |
| [x] | Operations guide | `docs/operations/OPERATIONS-GUIDE.md` |
| [x] | Final architecture, ER and sequence diagrams | `FINAL-DIAGRAMS.md` |
| [ ] | Contacts and escalation filled in | Owner: operations |
