# Large-scale deployment checklist

For 10,000 or more ATMs and 1,000 or more concurrent operators.

How to read the marks: **[x]** is verified in this repository (the evidence column names the test or file). **[ ]** is open: it needs a lab, a customer system or a person's decision, and nobody has done it.

## Design decisions

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | Backplane option chosen and rationale recorded (Redis recommended for on-premises) | 15A design doc, section 2 |
| [x] | Status projection engine selected for the fleet size (set-based, leader-elected, change-only writes) | 9C design doc, section 7 |
| [ ] | Engine page size and interval reviewed against measured cycle time on production hardware | `StatusProjection:PageSize`, `Interval` |

## Measured here (lab, not production)

| Done | Item | Evidence or owner |
|---|---|---|
| [x] | 10,000 ATMs, 6 devices each: first status cycle 12.7 s, steady 0.9 s | 9C scale test, `ATM360_SCALE_TEST=1` |
| [x] | 1,000 simulated ATMs through the real API and SQL: nothing lost, reconciliation clean | `The_1000_atm_stress_run_loses_nothing` |
| [x] | Broker restart recovery of the RabbitMQ relay | Live test |

## To do on production-like hardware

| Done | Item | Evidence or owner |
|---|---|---|
| [ ] | Ramp operator connections 100 to 1,500 with `tools/ATM360.LiveLoad`; connect p95 under 2 s, join p95 under 1 s, failed connects under 1% | 15A design doc, section 8 |
| [ ] | Delivery latency p95 under 2 s with synthetic ATM load running | Same |
| [ ] | 10,000-ATM simulated fleet (several simulator processes) against the real ingest path; zero failed batches | Simulator, 15C design doc |
| [ ] | Node kill and backplane kill during load; delivery resumes within 1 minute | 15A design doc, section 8 |
| [ ] | SQL: ingest write throughput, status engine cycle, partition and index maintenance windows under load | Owner: DBA |
| [ ] | Concurrent ingest and status engine cycle together (never measured) | Gap noted in 9C |

## Operations at scale

| Done | Item | Evidence or owner |
|---|---|---|
| [ ] | Rollout in waves with a stop condition (error rate and buffered-event thresholds) | Deployment guide section 10 |
| [ ] | Certificate issuance and expiry tracking automated for the whole estate | Owner: PKI |
