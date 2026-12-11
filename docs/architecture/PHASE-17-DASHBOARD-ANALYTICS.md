# Phase 17J and 17O: operations dashboard and operational analytics

PR 5 of 6. The dashboard pages appear only when the server has the operations API; the analytics endpoint exists only when `RemoteOperations:Enabled`.

## Operations dashboard (17J)

New pages in the WPF dashboard (`ATM.Dashboard.Core` view models, `ATM360.Dashboard` views):

| Page | Who sees it | What it does |
|---|---|---|
| **Operations** | Viewer and above | Lists commands newest first. Operators and above also get the send form and a Cancel button; supervisors also get Approve. |
| **Analytics** | Supervisor and above | The numbers below, for 7, 30 or 90 days. |

### Rules the screen follows

* **The form cannot name a command.** The command list is the server's catalogue (enabled commands only) and the parameter boxes are the names the catalogue gives. There is no free-text command, so no cash, card, PIN or transaction function can be sent from here, and the server still refuses anything outside the allow-list.
* **Before sending**, the form says who must approve ("needs approval from 1 supervisor other than you") or that the command only reads data.
* **Role-based visibility** follows the signed-in role and re-evaluates when the token is refreshed. Hiding is a convenience: the server decides, and its refusal text is shown (change freeze, scope, a disabled command).
* **Approve** is offered only on a pending command that still needs approvals, that the user did not request, and that the user has not already approved.
* **Cancel** is offered only while a command is pending or accepted.
* Every send uses a new idempotency key, so a double click cannot send twice. The reason is cleared after a successful send.
* **Live updates (SignalR)**: the API pushes `CommandChanged` to the same audience as alerts for that ATM (fleet, region, vendor and ATM groups, so a scoped operator receives only their scope). `NotifyingCommandStore` wraps the command store and pushes after the store accepts a create or update. A push failure never fails or delays a command. A client that misses a push catches up on refresh or reconnect, as for alerts.

## Operational analytics (17O)

`GET /api/v1/operations/analytics?days=30&top=10` (Supervisor, scoped to the viewer's regions and vendors). The pure calculator `OperationsAnalyticsCalculator` produces the report from data the endpoint reads: the newest 5000 commands, alerts (`FirstSeenUtc`, `ResolvedUtc`), `SelfHealingAction` events and `UncleanShutdownDetected` events (each capped at 20,000; a note says when a cap was hit).

| Metric | Definition |
|---|---|
| Most restarted ATMs | Completed restart commands (`services.restart`, `apps.restart`, `middleware.restart`, `atmapp.restart`) plus automatic restarts the self-healing engine started, per ATM. |
| Most frequent failures | Alerts started in the window, by alert type. |
| Agent stability | Agent starts that followed an unclean shutdown. Crashes per ATM that had at least one, scaled to 30 days. ATMs with no crash are not in the denominator, because the input has no list of healthy ATMs. |
| MTTR | Mean and median minutes from alert start to resolve, over resolved alerts only. |
| MTBF | Per ATM and alert type, the time from one incident resolving to the next starting; the mean of those gaps in hours. Needs two incidents on the same ATM and type with the earlier one resolved. |
| Command success rate | Completed over Completed, Failed and TimedOut. Pending, accepted, executing and canceled commands are left out. |
| Recovery rate | Share of incidents started in the window that have resolved by its end. |
| Auto-heal success | Per ATM and scenario, in time order: an action followed by recovery is *healed*; recovery with no action is *self-cleared*; an escalation is *escalated*, and a recovery after one is *recovered after escalation* (a person fixed it, not counted as healed). Success is healed over healed plus escalated. |
| Workload | Per person: commands requested, completed, failed, approvals given, median minutes from request to their approval. Counts activity to balance work and find approval bottlenecks. It is not a quality or performance score and is shown only to supervisors. |

Self-healing steps come from the journal events written in PR 3 (`SelfHealingAction`, text `"{scenario} {step}: {detail}"`), read by `HealingParser`.

## Verified and not verified

Verified by automated tests: every metric above with hand-computed cases (including empty input, the window, ties, unresolved incidents, the escalation path), the parser, view model behaviour (catalogue filtering, form validation, sending, refusal display, approve and cancel rules, live row updates, role-based navigation, a shell without operations), the 401/403/404 behaviour of the analytics endpoint, and `NotifyingCommandStore` (push on create and update, no push on a refused write, a failing hub does not fail the write).

**Not verified:**

* The WPF views are compiled but have never been run or seen on Windows: layout, binding at run time and keyboard and screen-reader behaviour are untested. They use the existing styles and carry automation names, but nobody has tried them with a screen reader.
* The analytics queries (EF Core over `alr.Alerts`, `evt.HardwareEvents` joined to the ATM list) were never run against SQL Server, so the translation of the `Attributes.Contains(...)` filter and the query plans on a large events table are unchecked. Because attributes are searched as text, a very large event table may need an index or a narrower filter.
* The `CommandChanged` push was tested through the notifier seam, not through a real SignalR connection and the dashboard's hub client.
* The numbers have not been compared with real fleet data; definitions are stated above so they can be reviewed against the bank's own reporting.
