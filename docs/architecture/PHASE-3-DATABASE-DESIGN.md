# ATM360 – Phase 3: Database Design

| | |
|---|---|
| **Phase** | 3 of 15 – Database Design |
| **Builds on** | [Phase 1 – Solution Architecture](PHASE-1-SOLUTION-ARCHITECTURE.md), [Phase 2 – Domain Model](PHASE-2-DOMAIN-MODEL.md) (both approved) |
| **Deliverables** | This document, the SQL scripts in [`db/`](../../db/) (complete, with sample data), ER diagram (section 2) |
| **Target** | SQL Server 2022, compatibility level 160 |
| **Status** | Draft for approval |

## 0. What was verified, and what was not

The scripts were **executed, not just written**: a clean database was built from scripts 00 to 10 on **SQL Server 2022 (Developer edition, Linux container)**, the validation script returned no failures, and 13 self-checking behavioural tests passed twice in a row ([`db/tests/Smoke_Tests.sql`](../../db/tests/Smoke_Tests.sql)): heartbeat upsert, silent-ATM sweep, event idempotency, one-live-alert rule, check constraints, audit hash chain and tamper detection, partition roll-forward, archive-and-truncate retention, alert archiving, temporal configuration history, cold-partition compression, read-model views, and least-privilege roles.

**Not verified here** (to be done in your environment before go-live): Windows Server hosting, Always On availability groups, SQL Server Agent job execution (the jobs were created but Agent does not run in the test container), TDE, and behaviour at production volume. Sizing figures in section 7 come from a **synthetic 1-million-row test**; treat them as planning numbers until Phase 15's load test replaces them.

## 1. Design decisions and conventions

| # | Decision | Reason |
|---|---|---|
| 1 | **Surrogate `INT`/`BIGINT` identity keys; Phase 2's GUID identity kept as a `...Uid` column** (`AtmUid`, `DeviceUid`, `CassetteUid`, `AlertUid`) | Narrow clustered keys keep every index small, which matters most on the event table. The GUID gives the API and exports a stable public identity. `NEWSEQUENTIALID()` avoids page splits. |
| 2 | **`EventId` stays a GUID, but the idempotency key is `(OccurredUtc, AtmId, AgentSequence)`** | The clustered primary key is the dedupe mechanism: a redelivered event fails with error 2627 and the ingestion writer treats that as "already stored". SQL Server requires the partition column inside every unique key, so the time column leads. `EventId` is indexed for lookups. |
| 3 | **`OccurredUtc` is immutable and out-of-window events are quarantined, not rewritten** | Rewriting a timestamp would make the key differ between retries and break idempotency. `evt.QuarantinedEvents` stores a hash and metadata only, never the raw payload. |
| 4 | **No foreign keys from `evt.HardwareEvents` to inventory** | At 100s of rows per second, FK probes cost more than they protect. The ingestion layer validates `AtmId`/`DeviceId` against an in-memory cache. Every low-volume table has full FKs, and `99_Validate.sql` fails the deployment if any FK or check is untrusted. |
| 5 | **Enumerations are `TINYINT` with FKs to small `ref.*` tables** | Integrity without joins on hot paths. Values match Phase 2 exactly and are append-only. |
| 6 | **`ATMStatus` is stored inline on `ATM`; `DeviceStatus` is one row per device; `ATMHealth` is one row per ATM** | These are the Phase 2 current-state snapshots. They are the read model the dashboard queries, so no screen ever aggregates raw events. History lives in `HardwareEvents`, `ATMHealthHistory`, `CashLevelHistory`. |
| 7 | **`NULL` means "not supported or not reported", never a default OK** | Matches the Phase 2 capability rule. Component health scores, `PaperState`, `TamperActive`, etc. are nullable on purpose. |
| 8 | **Class-specific details that nobody filters on go in a validated JSON column** (`DetailJson`, `Attributes`, `CapabilitiesJson`); anything monitoring filters on is a real column | Avoids one table per device class and per vendor, while keeping the hot queries index-friendly. `ISJSON` check constraints guarantee well-formed data. |
| 9 | **All time is UTC `datetime2(3)`**; device time and received time are both stored | Phase 1 clock-skew rule. |
| 10 | **`READ_COMMITTED_SNAPSHOT` + `ALLOW_SNAPSHOT_ISOLATION`, Accelerated Database Recovery on** | Dashboards never block ingestion; long maintenance transactions do not bloat the log. |
| 11 | **`rowversion` on mutable aggregates** | Optimistic concurrency for EF Core. |
| 12 | **The SQL scripts are the source of truth, not EF Core migrations** | EF Core cannot express partition schemes, filtered indexes with these predicates, temporal retention, or the audit chain. EF maps onto the existing schema (scaffold or hand-written configurations); schema changes ship as versioned SQL via a migration runner (for example DbUp or the bank's release tooling). |
| 13 | **Bulk write path uses `SqlBulkCopy` for events; EF Core for aggregates** | Phase 1 §8.2. Duplicate-key handling on bulk batches: retry the failed batch row-wise, skipping 2627. |
| 14 | **Application connections keep `QUOTED_IDENTIFIER ON`** (the .NET default) | Required by filtered indexes and the persisted computed column. `sqlcmd` needs `-I`. This was found by testing and is noted in the deployment README. |

## 2. ER diagram

```mermaid
erDiagram
    ATMVendor ||--o{ ATM : "VendorId"
    ATM ||--o{ ATMDevice : "AtmId"
    ATM ||--|| ATMHealth : "AtmId"
    ATM ||--|| Heartbeat : "AtmId"
    ATMDevice ||--|| DeviceStatus : "DeviceId"
    ATMDevice ||--o{ CashCassette : "DeviceId"
    ATM ||--o{ Alerts : "AtmId"
    ATMDevice |o--o{ Alerts : "DeviceId (optional)"
    Alerts ||--o{ AlertHistory : "AlertId"
    ATM ||..o{ HardwareEvents : "AtmId (logical, no FK)"
    ATMDevice |o..o{ HardwareEvents : "DeviceId (logical, no FK)"
    Alerts }o..o| HardwareEvents : "CausedByEventId (logical)"
    ATM ||..o{ ATMHealthHistory : "AtmId (logical)"
    ATM ||..o{ HeartbeatSample : "AtmId (logical)"
    CashCassette ||..o{ CashLevelHistory : "CassetteId (logical)"

    ATMVendor {
        int VendorId PK
        tinyint VendorType FK
        nvarchar Name
        varchar ProfileVersion
        bit IsActive
    }
    ATM {
        int AtmId PK
        uniqueidentifier AtmUid UK
        nvarchar TerminalId UK
        int VendorId FK
        nvarchar Region
        tinyint SiteCriticality FK
        tinyint Connectivity FK
        tinyint Operational FK
        datetime2 MaintenanceStartUtc
        datetime2 MaintenanceEndUtc
        smallint CellKey
        bit IsActive
    }
    ATMDevice {
        int DeviceId PK
        int AtmId FK
        tinyint DeviceClass FK
        nvarchar LogicalName
        nvarchar CapabilitiesJson
    }
    DeviceStatus {
        int DeviceId PK, FK
        tinyint State FK
        tinyint Alarm FK
        tinyint PaperState
        bit TamperActive
        bit AnyDoorOpen
        bit SafeOpen
        datetime2 ObservedUtc
        datetime2 ReceivedUtc
    }
    CashCassette {
        int CassetteId PK
        int DeviceId FK
        smallint UnitNumber
        tinyint CassetteType FK
        char CurrencyCode
        int NoteCount
        int Capacity
        int LowThreshold
        int HighThreshold
        tinyint CashState FK
    }
    ATMHealth {
        int AtmId PK, FK
        tinyint OverallScore
        tinyint HealthState FK
        varchar AlgorithmVersion
        datetime2 CalculatedUtc
    }
    Heartbeat {
        int AtmId PK, FK
        datetime2 LastSeenUtc
        bigint LastAgentSequence
        int BufferedEventCount
    }
    HardwareEvents {
        datetime2 OccurredUtc PK
        int AtmId PK
        bigint AgentSequence PK
        uniqueidentifier EventId
        int DeviceId
        tinyint EventClass
        varchar EventType
        tinyint Severity
        bit Replayed
    }
    Alerts {
        bigint AlertId PK
        int AtmId FK
        int DeviceId FK
        varchar AlertType
        tinyint Severity FK
        tinyint State FK
        int OccurrenceCount
        uniqueidentifier CausedByEventId
    }
    AlertHistory {
        bigint AlertId PK, FK
        bigint HistoryId PK
        tinyint Action FK
        nvarchar Actor
    }
    ATMHealthHistory {
        datetime2 CalculatedUtc PK
        int AtmId PK
        tinyint OverallScore
    }
    HeartbeatSample {
        datetime2 SampledUtc PK
        int AtmId PK
    }
    CashLevelHistory {
        datetime2 ObservedUtc PK
        int CassetteId PK
        int NoteCount
    }
```

Two tables sit outside the entity graph by design: `cfg.Configuration` (system-versioned, scope-keyed) and `aud.AuditLog` (hash-chained, append-only). `ref.*` lookup tables (14) are referenced by FK from the tables above and omitted from the diagram for readability.

## 3. Table catalog

All 12 required tables are present. Supporting tables are marked **(+)** and exist because a later phase needs them (trends, forecasting, retention).

| Schema.Table | Rows (baseline 10k ATMs) | Primary key | Foreign keys | Notes |
|---|---|---|---|---|
| `core.ATMVendor` | ~6 | `VendorId` | `VendorType` → ref | One active row per vendor type (filtered unique index). Holds the vendor profile version, the hook for Phase 1's data-driven vendor profiles. |
| `core.ATM` | 10,000 | `AtmId` | Vendor, SiteCriticality, Connectivity, Operational | Unique `TerminalId`, `AtmUid`. Inline `ATMStatus` and maintenance window with a check that end is after start. `CellKey` reserves the Phase 1 sharding path. |
| `core.ATMDevice` | ~60,000 | `DeviceId` | ATM, DeviceClass | Unique on (`AtmId`, `DeviceClass`, `LogicalName`). Capabilities as JSON. |
| `core.DeviceStatus` | ~60,000 | `DeviceId` (1:1) | Device, State, Alarm | Nullable flag columns for paper, toner, tamper, doors, safe. Check: observed time is not more than 5 minutes after received time. |
| `core.CashCassette` | ~160,000 | `CassetteId` | Device, CassetteType, CashState | Unique (`DeviceId`, `UnitNumber`). Check: `Low < High <= Capacity`. `PercentFull` is a persisted computed column. `DataQualityFlag` carries the Phase 2 "vendor status disagrees with computed level" signal. |
| `core.ATMHealth` | 10,000 | `AtmId` (1:1) | ATM, HealthState | Component scores nullable (excluded when not supported). Range checks 0 to 100. |
| `core.Heartbeat` | 10,000 | `AtmId` (1:1) | ATM | **Latest** heartbeat only, upserted about every 30 s. Never one row per beat. |
| `evt.HardwareEvents` | ~7 M/day | (`OccurredUtc`, `AtmId`, `AgentSequence`) | none (by design, see 1.4) | Monthly partitions, append-only, `Attributes` JSON validated. |
| `alr.Alerts` | ~thousands live | `AlertId` | ATM, Device, Severity, State | Filtered unique index enforces one live alert per (ATM, device, type). Checks: resolved needs reason; acknowledged needs who and when. |
| `alr.AlertHistory` | ~5 per alert | (`AlertId`, `HistoryId`) | Alert, Action, From/To state | Clustered by alert so a whole history is one range read. |
| `cfg.Configuration` | ~100s | `ConfigId`; unique (`Scope`, `ScopeId`, `ScopeKey`, `ConfigKey`) | none | **Temporal (system-versioned)**: every change is kept in `cfg.ConfigurationHistory`. Scope: Global, Vendor, Region, Atm. No secrets, ever. |
| `aud.AuditLog` | low, steady | (`OccurredUtc`, `AuditId`) | none | Hash-chained; writes only through `aud.usp_AppendAuditLog`. |
| `core.HeartbeatSample` (+) | ATMs x 288/day | (`SampledUtc`, `AtmId`) | none | One row per ATM per 5 minutes for connectivity trends (Phase 10/14). 14-day retention. |
| `core.CashLevelHistory` (+) | on change | (`ObservedUtc`, `CassetteId`) | none | Input to cash-out prediction (Phase 14). |
| `core.ATMHealthHistory` (+) | sampled | (`CalculatedUtc`, `AtmId`) | none | Input to Historical Trends screen (Phase 10) and Phase 12. |
| `evt.QuarantinedEvents` (+) | rare | `QuarantineId` | none | Rejected events: reason, hash, length. **No payload** (data minimisation). |
| `evt.HardwareEvents_Archive` (+) | up to 25 months | none (clustered columnstore) | none | Yearly partitions on the archive filegroup. |
| `alr.Alerts_Archive`, `alr.AlertHistory_Archive` (+) | 7 years | `AlertId` / (`AlertId`, `HistoryId`) | none | Page-compressed copies on the archive filegroup. |
| `aud.AuditChainHead` (+) | 1 | `ChainId = 1` | none | Holds the last hash; its row lock serialises audit writers so the chain cannot fork. |
| `ref.*` (14 tables) | tiny | `Value` | none | Phase 2 enumerations. |

Read-model views: `core.vw_AtmCurrentState` (fleet screens) and `core.vw_CashAttention` (cash screen).

## 4. Index strategy

### 4.1 Rules applied

* Every foreign key's child column is covered by an index or is the leading primary-key column.
* Indexes on partitioned tables are **partition-aligned**, so partition switching, truncation and partition-level rebuilds all work.
* Dashboard "problem" lists use **small filtered indexes** (rows in trouble are a tiny fraction of a healthy fleet), so a fleet of 10,000 ATMs answers "show me what is wrong" by reading a few hundred index rows.
* Filtered-index predicates cannot use `OR` or `BETWEEN`; found and fixed during testing (one index per flag on `DeviceStatus`).
* No index exists without a named query (4.2). Add more only with a Query Store regression, not by guess.

### 4.2 Index to workload map

| Index | Serves |
|---|---|
| `PK_HardwareEvents` (`OccurredUtc`, `AtmId`, `AgentSequence`) | Append-only inserts at the tail; idempotency; time-range scans for the Real-Time Events screen |
| `IX_HwEvents_Atm` (`AtmId`, `OccurredUtc` desc) | "Last N events of this ATM" (Device Detail) |
| `IX_HwEvents_Severe` (filtered `Severity >= 4`) | Alert Center and Real-Time Events severe-only feed |
| `IX_HwEvents_Vendor` (`VendorType`, `EventType`, `OccurredUtc`) | Vendor Summary screen |
| `IX_HwEvents_EventId` | Alert to cause lookup. One seek per partition (about 4 to 5 on the hot window), so callers pass `CausedByOccurredUtc` to also filter by time |
| `IX_HwEvents_Corr` (filtered, not null) | Correlation engine (Phase 7) |
| `IX_ATM_Vendor`, `IX_ATM_Region`, `IX_ATM_Status` (filtered `IsActive = 1`) | Fleet Overview filters and counts |
| `IX_DeviceStatus_Faulted`, `_Paper`, `_Tamper`, `_DoorOpen`, `_SafeOpen` | Faulted devices, paper problems, tamper, door open, safe open |
| `IX_CashCassette_Attention` (filtered `CashState >= 2 AND <> 8`) | Cash Monitoring screen |
| `IX_ATMHealth_Score` | Worst-health-first lists |
| `IX_Heartbeat_LastSeen` | Silent-ATM sweep (range scan on the oldest `LastSeenUtc`) |
| `UQ_Alerts_OpenDedupe` (filtered `State <= 3`) | **Business rule**: one live alert per (ATM, device, type) |
| `IX_Alerts_Live` (filtered `State <= 3`) | Alert Center, ordered by severity then recency |
| `IX_Alerts_Atm`, `IX_Alerts_Correlation`, `IX_Alerts_ResolvedAge` | Per-ATM history, incidents, retention scan |
| `IX_Audit_Actor`, `IX_Audit_Entity` | Auditor questions: "what did this person do", "what happened to this object" |
| `IX_HeartbeatSample_Atm`, `IX_CashLevelHistory_Atm`, `IX_ATMHealthHistory_Atm` | Trend screens per ATM / cassette |

Query note: a filtered index is only used when the query's predicate implies the index predicate. Write `WHERE State <= 3`, not `State IN (1,2,3)`, in repository code for the live-alert queries.

## 5. Partition recommendations

One monthly partition function (`pf_MonthlyUtc`, `RANGE RIGHT`, `datetime2(3)`) is shared by all time-series tables; a yearly one serves the archive.

| Table | Partitioned? | Partition key | Granularity | Why |
|---|---|---|---|---|
| `evt.HardwareEvents` | **Yes** | `OccurredUtc` | Monthly | Highest volume; retention by partition, not by delete |
| `core.HeartbeatSample` | Yes | `SampledUtc` | Monthly | Short retention; whole-partition truncate plus small batch delete |
| `core.CashLevelHistory` | Yes | `ObservedUtc` | Monthly | Multi-year, grows steadily |
| `core.ATMHealthHistory` | Yes | `CalculatedUtc` | Monthly | Same |
| `aud.AuditLog` | Yes | `OccurredUtc` | Monthly | 7-year retention; partition-level export and purge |
| `evt.HardwareEvents_Archive` | Yes | `OccurredUtc` | **Yearly** | Columnstore; fewer, larger partitions compress better |
| `core.ATM`, `ATMDevice`, `DeviceStatus`, `CashCassette`, `ATMHealth`, `Heartbeat`, `Alerts`, `AlertHistory`, `Configuration`, `ref.*` | No | n/a | n/a | Small (millions at most); partitioning would add cost without benefit |

Operational rules:

* `core.usp_EnsurePartitions` (daily job) keeps at least 6 months of future monthly partitions and 3 years of yearly ones. `99_Validate.sql` fails if fewer than 3 future monthly boundaries exist, so a stopped job is caught.
* Filegroups: `FG_CORE` (default, inventory), `FG_EVENTS` (all monthly partitions, two files so allocation spreads), `FG_ARCHIVE`. At scale, add files to `FG_EVENTS` rather than moving partitions between filegroups; it keeps the partition scheme simple.
* Rows older than the first boundary (only possible if someone loads history) land in partition 1; the ingestion window (`Ingest.MaxEventAgeDays`, default 30) prevents this in normal operation.
* Partitions are never merged. Growth is 12 partitions per year, far below SQL Server's 15,000 limit.

## 6. Retention and archiving

### 6.1 Policy (defaults, all stored in `cfg.Configuration`)

| Data | Online | Then | Total | Mechanism |
|---|---|---|---|---|
| Hardware events, first 7 days | ROW-compressed (fast inserts) | PAGE-compressed | | `usp_CompressColdEventPartitions` (daily) |
| Hardware events | 90 days in rowstore | Move to columnstore archive | **25 months** from event time | `usp_ArchiveExpiredEvents`, `usp_PurgeTimeSeries` |
| Heartbeat samples | 14 days | purge | 14 days | `usp_PurgeTimeSeries` |
| Cash level history | 25 months | purge | 25 months | same |
| Health history | 13 months | purge | 13 months | same |
| Quarantined event metadata | 30 days | purge | 30 days | batched delete |
| Alerts (resolved/closed) | 24 months | Move to `Alerts_Archive` | **7 years** | batched move in one transaction per 1,000 alerts |
| Audit log | Online | **Never purged by default** (`PurgeEnabled = 0`) | 7 years minimum | Purge only after export to immutable storage is confirmed |

**These are proposals, not facts about your bank.** Confirm every number against the records-management policy and regulator requirements before go-live; they are one `UPDATE` each in `cfg.Configuration`, and the temporal table records who changed what.

### 6.2 Archive flow

```mermaid
flowchart LR
    ING["Ingestion<br/>SqlBulkCopy"] --> HOT["evt.HardwareEvents<br/>current partition<br/>ROW compression"]
    HOT -->|"after 7 days<br/>usp_CompressColdEventPartitions"| WARM["Same table, older partitions<br/>PAGE compression<br/>(up to 90 days)"]
    WARM -->|"usp_ArchiveExpiredEvents<br/>copy day by day,<br/>verify counts,<br/>TRUNCATE partition"| ARC["evt.HardwareEvents_Archive<br/>clustered columnstore<br/>yearly partitions<br/>FG_ARCHIVE"]
    ARC -->|"usp_PurgeTimeSeries<br/>truncate old year partitions,<br/>batch-delete the remainder"| GONE["Purged<br/>after 25 months"]
    ALR["alr.Alerts and AlertHistory<br/>resolved older than 24 months"] -->|"batch move,<br/>one transaction per 1,000"| ALRA["Alerts_Archive and<br/>AlertHistory_Archive<br/>7 years"]
    AUD["aud.AuditLog"] -->|"export to WORM storage,<br/>then enable purge"| AUDX["External immutable store"]
```

### 6.3 Why this archive design

* **Truncating a partition is metadata-only**, so expiring a month of 200 million rows takes seconds and generates almost no log. Row-by-row deletes would take hours and bloat the log.
* **Archiving is copy, verify, then truncate.** The copy runs one day at a time to bound log use and make the step restartable (a retry first removes that day from the archive). Row counts must match before the source partition is truncated; a mismatch raises error 50020 and stops. This was exercised in test T8.
* **Columnstore for the archive** gives roughly 3x less space than PAGE rowstore in the synthetic test and fast scans for historical analytics. Seeks by ATM on the archive are slower, which is acceptable for cold data.
* The sliding window is driven by configuration and scheduled by SQL Agent (`09_Agent_Jobs.sql`): ensure partitions 00:10, retention 02:00, compression 04:00, audit-chain verification weekly. In an availability group, run the same procedures from the worker service's leader lease or make each Agent step check for the primary replica.

## 7. Capacity (measured on synthetic data, plus estimates)

Measured with 1,000,000 synthetic events (realistic column widths, varied types; real data will differ):

| Form | Bytes per row, all indexes included |
|---|---|
| Rowstore, ROW compression | about **332** |
| Rowstore, PAGE compression | about **161** |
| Columnstore archive | about **50** (the GUID `EventId` limits compression; plan **50 to 80** for real data) |

Projection with Phase 1's assumptions (after edge filtering, 0.5 events per ATM per minute):

| | Baseline: 10,000 ATMs (7.2 M events/day) | Ceiling: 50,000 ATMs at 1 event/min (72 M/day) |
|---|---|---|
| Hot, days 1 to 7, ROW | ≈ 17 GB | ≈ 170 GB |
| Warm, days 8 to 90, PAGE | ≈ 96 GB | ≈ 960 GB |
| Archive, months 4 to 25 | ≈ 230 to 380 GB | ≈ 2.3 to 3.8 TB |
| Log volume | size for the daily bulk insert plus one full partition-level maintenance operation; start at 100 GB | start at 500 GB |

Throughput: the clustered key is time-leading, so inserts append at the tail of the newest partition (no random page splits). Phase 15 replaces these estimates with a load test; the numbers above are enough to order storage.

## 8. Security, backup and availability

### 8.1 Roles and service accounts

Scripts create roles only; mapping to your accounts is a deployment step, for example:

```sql
CREATE USER [<DOMAIN>\svc-atm360-ingest$] FROM WINDOWS;   -- gMSA for the ingestion nodes
ALTER ROLE atm360_ingest ADD MEMBER [<DOMAIN>\svc-atm360-ingest$];
```

| Role | Can | Cannot |
|---|---|---|
| `atm360_ingest` | Insert events and quarantine rows, upsert device/cassette status, execute the heartbeat and audit procedures | Read alerts, update or delete events, touch the audit table |
| `atm360_worker` | Read inventory/events/config, write alerts and health, run retention and partition procedures | Delete events directly |
| `atm360_api` | Read inventory, events, alerts, config; acknowledge or suppress alerts | Write inventory, delete anything |
| `atm360_auditor` | Read `aud.*`, verify the chain | Change anything |
| `atm360_dba_ops` | Run maintenance procedures | Read business data directly |

Enforced in the scripts and tested (T13): nobody, including the application roles, can `INSERT`/`UPDATE`/`DELETE` `aud.AuditLog` or read the chain head directly; events are immutable to every application role. Maintenance procedures use `EXECUTE AS OWNER` so partition DDL does not require granting `ALTER`.

### 8.2 Data protection

* **TDE** on the database and backups (certificate managed by the bank's key process). Enable after creation; it is an instance-level operation and not scripted here.
* **No secrets in `cfg.Configuration`** (SMTP, webhook and API credentials stay in the enterprise vault or DPAPI store, per Phase 1). Column-level **Always Encrypted** is not used because nothing in this schema is a secret; if Phase 11 stores recipient contact data, it will be reviewed then.
* **No cardholder data columns exist.** `Attributes` is allow-listed by the ingestion layer, and the Phase 1 rule that the agent drops unknown fields is the first control. The database check (`ISJSON`) guarantees format only, not content, which is why the quarantine stores a hash instead of the payload.
* **Audit log**: SHA-256 hash chain, verified weekly by job and on demand by `aud.usp_VerifyAuditChain` (test T6 proves tampering is detected). Hash-chaining is tamper-evident, not tamper-proof; a DBA who can rewrite the whole chain defeats it. Mitigation: export hash checkpoints to an external system with the SIEM, and consider SQL Server 2022 **ledger tables** if the bank's auditors require cryptographic proof (not combined here because ledger tables and partitioning have restrictions to be assessed against your edition and version).

### 8.3 Backup, recovery and HA

* **Recovery model FULL**; full backup daily, differential every 4 to 6 hours, **log backup every 5 to 15 minutes** (RPO target from Phase 1: 0 in the primary data center via synchronous availability group, 30 seconds or less to DR).
* **Always On availability group**: synchronous replica in the primary data center, asynchronous replica in DR (Phase 1 §9). Create SQL Agent jobs and logins on every replica.
* Because old partitions are truncated after archiving, the **archive filegroup is the long-term record**; include `FG_ARCHIVE` in a separate, less frequent backup schedule and test restoring it.
* `CHECKDB` weekly on a secondary replica; statistics maintenance and index reorganisation using the bank's standard tooling (not scripted here; partition-aware maintenance should target only partitions that changed).
* Restore drills: restore to a point in time, then run `99_Validate.sql` and `aud.usp_VerifyAuditChain`.

## 9. Multi-vendor considerations at the database layer (DN, NCR, Hyosung, GRG, OKI)

The schema stores **no vendor-specific columns**. Vendor variation is absorbed as follows (vendor behaviour itself is verified in the Phase 5 spike, **[verify]**):

| Vendor difference | Database response |
|---|---|
| Recycler exposed as one unit or as CDM + CIM parts | One `CashCassette` list per device with `CassetteType` (Dispense, Recycle, Deposit, Reject, Retract); the adapter merges, the database does not care |
| Some vendors report counts, others only status | `NoteCount` required, `CashState` required; vendors without counts are marked by the capability JSON and the `DataQualityFlag`/unknown handling from Phase 2 |
| SIU sensor and door naming differs | Canonical flags (`TamperActive`, `AnyDoorOpen`, `SafeOpen`) as columns; the vendor's full sensor list in `DetailJson` |
| Extra status detail only in vendor extensions | `DeviceStatus.VendorDetail` and `RawXfsStatusCode` for diagnostics; never used for logic |
| XFS version differences | `ATM.XfsVersion`, `ATMVendor.SupportedXfsVersions`; mapping is in adapters |
| Vendor reporting needs | `HardwareEvents.VendorType` is denormalised so vendor dashboards need no join |
| Vendor profile hot-fixes | `ATMVendor.ProfileVersion` plus `cfg.Configuration` (Vendor scope) |

## 10. ATM-specific considerations

* **Silent is not faulty**: `Connectivity` (ATM) is a separate column from device `State`; the heartbeat table drives the former only.
* **Replay after outages**: ordering is by `OccurredUtc`; the `Replayed` flag travels with events and alerts so stale replays never page (Phase 2 rule). `CK_DeviceStatus_Skew` tolerates small clock skew but not future-dated status.
* **Reconnect storms**: `usp_UpsertHeartbeat` is update-first with a duplicate-key fallback, so concurrent first connections from two ingestion nodes cannot fail; sampled heartbeat history is capped at one row per ATM per 5 minutes.
* **Maintenance visits**: the window lives on the ATM row; tamper outside a window is evaluated by the alert engine, not hidden by the schema.
* **Counter anomalies**: `DataQualityFlag` and the absence of a `NoteCount <= Capacity` constraint are deliberate (vendors transiently over-report; Phase 2 says flag, do not reject).
* **High-frequency tables stay narrow**: the event row has no free-text column beyond one bounded JSON field.

## 11. Risks and mitigations

| # | Risk | Mitigation |
|---|---|---|
| R1 | Partition maintenance job stops; inserts pile into the last partition | `99_Validate.sql` and a monitoring check fail when fewer than 3 future boundaries exist; 6-month look-ahead gives time to react |
| R2 | Archive copy interrupted | Restartable by day; truncate only after counts match; failure raises an error and is audited |
| R3 | A very large monthly partition makes `TRUNCATE`/rebuild disruptive | Archiving runs day by day; PAGE rebuilds are per partition and online on Enterprise. If the ceiling (50k ATMs) is reached, switch to weekly partitions (change the function before go-live; the procedures work with any boundary spacing) |
| R4 | Duplicate key handling slows bulk inserts | Ingestion catches 2627 on a batch and retries row-wise; replays are rare |
| R5 | Filtered indexes unused because queries are written differently | Repository code reviewed against section 4.2; Query Store regression check in CI |
| R6 | Clock-wild ATM floods quarantine | Quarantine rows are small, purged at 30 days; the alert engine raises a clock-skew alert from `Heartbeat.ClockOffsetMs` |
| R7 | Hash chain bottleneck under heavy audit writes | Audit volume is low by design (user and configuration actions); not used for event data |
| R8 | Retention defaults wrong for the bank | All values are configuration with change history; audit purge is off until export is confirmed |
| R9 | Linux-container testing hides Windows or edition differences | Re-run `99_Validate.sql` and `Smoke_Tests.sql` on the target Windows Server instance as a deployment gate; online index operations need Enterprise (the compression procedure falls back to offline otherwise) |
| R10 | Scripts diverge from EF Core model | Decision 12: SQL is the source of truth; add an automated test that scaffolds the model from a fresh database in CI |
| R11 | `Configuration` temporal history grows | Config changes are rare; history is kept for audit |

## 12. Deployment and verification

Order and exact commands are in [`db/README.md`](../../db/README.md): scripts 00 to 09, then `99_Validate.sql`, then (non-production only) `10_Sample_Data_DEV_ONLY.sql` and `tests/Smoke_Tests.sql`. The sample data loads 10 fictional ATMs (two per vendor) with deliberate faults so every dashboard state has data (paper low, dispenser hardware error, door open, cassette low and empty, silent ATM, resolved replay alert). The script refuses to run if any real ATM exists.

## 13. Traceability

| Required in the brief | Delivered |
|---|---|
| SQL Server database, 12 named tables | Scripts 00 to 04 (all 12 tables plus supporting tables) |
| Primary keys, foreign keys | Section 3 and scripts 03, 04; trusted-constraint check in 99 |
| Indexes | Section 4, script 05 |
| Partition recommendations | Section 5, script 02, procedure `usp_EnsurePartitions` |
| Retention policies | Section 6.1, `usp_ApplyRetention`, configuration seed (script 08) |
| Archiving strategy | Section 6.2 and 6.3, `usp_ArchiveExpiredEvents`, archive tables |
| Complete SQL scripts | `db/00` to `db/99` |
| Sample data | `db/10_Sample_Data_DEV_ONLY.sql` (plus production seed in 08) |
| ER diagram | Section 2 |

**Hand-off to Phase 4:** none of the database design constrains the XFS framework. Phase 5 and later phases consume the canonical values defined by the `ref.*` tables; Phase 7 writes `HardwareEvents` using the idempotency rule in decision 2; Phase 9 reads through the views and filtered indexes in section 4.

---

## Approval request

1. Please confirm the **retention defaults** in section 6.1 (or give me your policy numbers), the **surrogate-key plus Uid** approach, and the **no-FK-on-events** decision.
2. Shall I proceed to **Phase 4 – XFS Core Framework** (solution structure; `XFS.Core`, `XFS.Contracts`, `XFS.Native`, `XFS.Events`; P/Invoke wrappers, structures, safe handles, memory management, error translation, exceptions, thread-safety design, complete source code)? Phase 4 is the first phase with C# code, and it needs the runtime decision from Phase 1 (D1: target .NET 10 LTS, which I assumed when you approved). Please say now if you want .NET 8 instead.

I will not start Phase 4 until you approve.
