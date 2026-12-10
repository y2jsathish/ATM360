# Live (SignalR) scale-out deployment

Design and option comparison: `docs/architecture/PHASE-15A-SIGNALR-SCALE-OUT.md`. This folder holds only the deployable pieces.

| File | Use |
|---|---|
| `appsettings.Live.Redis.example.json` | Redis backplane (recommended for the on-premises IIS estate). Merge into the user site AND the agent site. |
| `appsettings.Live.RabbitMq.example.json` | RabbitMQ relay, for estates that already run a broker. Merge into both sites. |
| `appsettings.Live.AzureSignalR.example.json` | Azure SignalR Service. The connection string is a secret: set it as an environment variable, never in a file. |
| `docker-compose.redis.yml`, `docker-compose.rabbitmq.yml` | Lab and pilot brokers. Production brokers need your own HA, TLS and backup design. |
| `Verify-Live.ps1` | Post-deploy check of the live path. Needs PowerShell 7 (not run in the build environment). |

## Secrets
Never commit these. Set them as machine environment variables on the IIS host (double underscore for nesting):

- `Live__Redis__ConnectionString` (when it carries a password)
- `Live__RabbitMq__Password`
- `Live__Azure__ConnectionString` (Azure SignalR Service access key connection string)

## Order of rollout
1. Apply `db/17_LivePresence.sql` (re-runnable), then `db/99_Validate.sql`.
2. Stand up the broker. Confirm both sites can reach it (TCP 6379/6380 for Redis, 5672/5671 for RabbitMQ).
3. Deploy the new build to the agent site first (it only publishes), then the user-site nodes one at a time. A node with `Live:Backplane` set and another without will not see each other's messages until all nodes have it, so do the user-site nodes in one maintenance window or accept brief partial delivery.
4. Run `Verify-Live.ps1`, then the load tool (see below).

## IIS and load balancer
- WebSockets feature installed on every user-site node.
- Load balancer: no sticky sessions are needed when clients use WebSockets (the dashboard does). Keep sticky sessions on if long-polling fallback must work. Idle timeout of at least 120 s, and health probe on `/health/ready`.
- Do not terminate WebSockets at a proxy with a shorter idle timeout than the hub keep-alive (15 s default).

## Rollback
Set `Live:Backplane` to `None` (or remove the `Live` section) on each node and recycle the app pool. The hub falls back to single-node behaviour. Nothing in the database depends on a backplane; `core.DashboardSession` is only presence and can stay. To undo the schema as well, `DROP PROCEDURE core.usp_ReportLiveSessions; DROP TABLE core.DashboardSession;` after the nodes no longer run the 15A build.

## Load test
`dotnet run --project tools/ATM360.LiveLoad -- --url https://host/hubs/dashboard --connections 1500 --ramp 50 --hold 300 --group fleet`
with `ATM360_LOAD_TOKEN` set to a Viewer or Supervisor token. Run it from a separate machine, ideally several at once (one process holds a few thousand connections at most). Watch node CPU, memory, and the `/api/v1/live/presence` count while it runs.
