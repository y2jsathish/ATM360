# Metric definitions

The portal calculates **nothing** itself. Every figure is produced by the existing API; this page documents what those figures mean, copied from `src/Analytics/ATM.Analytics.Core/Reliability.cs`.

* **Failure**: an alert of at least the configured minimum severity (`AnalyticsOptions.FailureMinSeverity`) whose start falls in the window.
* **Downtime**: time covered by alert types listed in `AnalyticsOptions.OutageAlertTypes`, merged per ATM so overlapping faults count once, clipped to the window and to "now". An ATM that never raised such an alert has zero downtime.
* **Observed time**: per ATM, window start to the earlier of window end and now.
* **Availability %** = 100 x (1 - total downtime / total observed time), rounded to 3 decimals.
* **MTBF (h)** = (observed minutes - downtime minutes) / 60 / failures. Not defined when there were no failures.
* **MTTR (min)** = mean of (resolved time - start) for resolved failures. Failures still open are counted separately ("Open") and excluded, never estimated. Median and P90 use the same set.
* **Health score** (0-100, states Healthy, Degraded, Critical): produced by `src/Health`; the portal only shows `Overall` and the per-area scores with the `AlgorithmVersion` it was calculated with.
* **Connectivity** (Connected, Silent, Disconnected, Unknown) and **operational state**: decided by the status projection engine (`src/Status`). The portal displays them and never re-derives them.
* **Needing attention** (Overview) = Silent + Disconnected ATMs. This is a portal label for a sum of two API counts, not an SLA or API term.

No SLA target, penalty or business-hours rule is defined anywhere in the portal. Availability here is "alert-derived availability", not contractual uptime.
