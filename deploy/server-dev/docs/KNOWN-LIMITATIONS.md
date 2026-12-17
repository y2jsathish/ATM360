# Known limitations

**Not executed in the cloud environment** (Linux container; no Windows Server, no WPF display, no real ATM):
* `Install-ATM360Server.ps1`, `Verify-ATM360Server.ps1`, `Rollback-ATM360Server.ps1` on Windows: Windows service creation, certificate store import, private-key ACLs, firewall, Schannel checks, virtual-account SQL logins (`CREATE LOGIN [NT SERVICE\...] FROM WINDOWS`). Parsed and `-DryRun` only.
* Windows Server hosting of the API (Kestrel as a Windows service via `UseWindowsService`). The API itself ran as a normal process on Linux.
* The WPF dashboard (`dashboard\`): compiled and published, never launched. The live data it uses (REST + SignalR) was exercised with a SignalR client instead.
* mTLS against the real DN200V and the real Agent 0.3.0 (transport is disabled on it). The replay uses the same contract with a DEV CA certificate.
* Windows integrated SQL authentication. The sandbox used three SQL logins with the same roles.
* SQL Server on Windows, AlwaysOn, backup/restore of a large database, retention jobs over time.

**Functional gaps**
* Agent 0.3.0 does not publish CIM cash units; the server side is ready. Only units 5, 8, 9, 10 are verified on the DN200V; the other six are unknown.
* CIM units are not shown in the WPF dashboard, raise no alerts by themselves, and CIM is not a "critical" device class for the operational state.
* "Agent registration" is by pre-registration (`Register-Atms.sql`) and the certificate's CN; an unknown terminal is refused (404), there is no self-enrolment. That is deliberate.
* A registered ATM that has never sent a heartbeat shows an open `AtmOffline` alert (Critical) from the first sweep, and while it is open it suppresses the ATM's other alerts. It resolves after the first heartbeat plus the resolve hold. Consider whether new ATMs should start in a "not yet seen" state.
* A Disconnected ATM turns Degraded because its own `AtmOffline` alert (severity 5) counts as a serious alert, so the operational state is not simply "last known".
* Health scores need a few minutes after first data; the dashboard shows Unknown until then.
* The health-parts row added to the WPF detail view (`Devices | Agent and service | Network`) is untested visually.
* Offline buffering, retry with back-off and sequence tracking live in the agent (`ATM.Agent.Transport`); the server side was tested against that real client code in `SimulatorIntegrationTests` (dark ATM, buffered events in order, replay), not against the DN200V.
* `DevToken` authentication is for the lab. A real deployment needs an OIDC provider.
* In the two-site topology the agent site holds no hub, so live `EventsAccepted` pushes to dashboards need a SignalR backplane (Redis or Azure SignalR). Without one, dashboards still receive `AtmStatusChanged` and `AlertChanged` from the user site (verified), and read events through the API.
* On a fresh database the first InService after the first heartbeat took 77 s in the replay (AtmOffline resolve hold). Expect the same on a new lab install.
* The package `api/` is a win-x64 publish; it was not started on Linux (native SqlClient assets differ). The same source was published for linux and run for the e2e.
* **DEV runs the API and the workers under one SQL identity.** `NT SERVICE\ATM360-UserSite` is a member of both `atm360_api` and `atm360_worker`. `db/11_Alerting.sql` denies the API role `SELECT` on `alr.NotificationChannels`, `alr.NotificationOutbox` and `alr.EscalationSteps`, and a DENY beats the worker's GRANT, so the alert engine could not start and `/health/ready` returned 503. The DEV installer therefore runs `sql\Allow-SingleIdentityWorker.sql`, which lifts those three DENYs. Consequence: in DEV the API's SQL identity can read notification targets (webhook URLs). A production install gives the worker its own login (`-WorkerLogin` different from `-UserSiteLogin`), which keeps the DENYs; this was found on the first real Windows run because the Linux end-to-end runs used a broader login.

## DEV CA has no revocation list (agent `Transport.RevocationCheck`)
The agent validates the server certificate with online revocation checking. The DEV CA publishes no CRL/OCSP, so a real agent reports `RevocationStatusUnknown` and delivers nothing (found on the first DN200V run). Agent 0.3.1 adds `Transport.RevocationCheck` (`Online` default, `Offline`, `NoCheck`); the DEV setup uses `NoCheck`. Chain, host name and expiry are still validated. Production keeps `Online` and needs a CRL distribution point or OCSP responder on the issuing CA.
