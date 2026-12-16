# workers\

There is nothing to run from this folder. In the ATM360 architecture the background engines are **hosted inside the user site** (`api\`, service `ATM360-UserSite`):

| Engine | Switch (user site configuration) | Notes |
|---|---|---|
| Status projection (connectivity, operational state, device state) | `StatusProjection:Enabled = true` | The single status writer. `sql\Enable-StatusProjection.sql` must have been run (`cfg Status.ProjectionEngine = 1`). |
| Alert engine | `Alerting:Enabled = true` | Leader-elected with a SQL application lock, so extra nodes stand by. |
| Health scoring | `HealthScoring:Enabled = true` | Same. |
| Older status sweep (Phase 16) | `StatusDerivation:Enabled = false` | Must stay off: starting it together with the projection engine is refused at start-up. |

They connect with `ConnectionStrings:Worker` (database role `atm360_worker`), a different connection string from the API's. The agent site has all of them off and no worker string.

To scale out, install the same package on a second server with the same parameters and a SignalR backplane (`deploy\live` in the repository); do not run a second copy of the engines by hand.
