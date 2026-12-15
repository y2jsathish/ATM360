# ATM360 Agent 0.4.0 release notes (Phase 15E, partial)

Version rule: CI builds `0.4.0-ci.<run number>`. It is newer than 0.3.0, so it upgrades it; 0.3.0 is untouched.

## Changed
- Canonical, nullable cash-unit model, a comparer and a reconciler (tested logic).
- New agent event `CashUnitChanged` (counts and face values only) for dispenser and recycler cash units.
- User events from a cash device now also trigger one coalesced read-only status read (service events already did).
- Server: device class 8 `CashAcceptor` accepted by `POST /cash` validation; **database script `db/30_CashAcceptor_DeviceClass.sql` must be run on existing databases** (also fixes registration of the CIM device that 0.3.0 introduced).

## Not in this release
CIM cash-unit reading, CIM denomination counts, CIM event decoding, new cash API endpoints, dashboard changes, performance measurements. CIM items need the DN XFS CIM definitions (see the implementation doc).

## Status
Not validated on a DN200V. Mocked and synthetic tests prove logic only.
