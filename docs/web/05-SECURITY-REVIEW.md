# ATM360.Web security review (self-review)

Reviewer: the author of the code (Claude). This is a code-level self-review, **not** an independent penetration test, and nothing here was tested against Entra ID or on Windows. Evidence column says what actually ran.

| # | Requirement | Implementation | Evidence |
|---|---|---|---|
| 1 | HTTPS only | Kestrel HTTPS endpoint only; `UseHttpsRedirection`, HSTS outside Development; `Portal:Api:BaseUrl` must be https or startup fails | `OptionsTests.Plain_http_api_url...`; host test over https |
| 2 | OIDC code flow with PKCE (Entra) | `AddOpenIdConnect`, `ResponseType=code`, `UsePkce=true`, confidential client, `SaveTokens=false` | Code review only; **not run against a tenant** (`PortalHostTests.Entra_mode...` checks it never signs in locally) |
| 3 | Tokens never reach the browser | Access token kept in `ServerSessionCache` (server memory), cookie holds a random 192-bit session id only; prerender off so nothing is serialised into HTML; Blazor Server keeps C# state server-side | `Dev_login_issues_a_secure_httponly_cookie_that_holds_no_token...`, `ServerSessionCache` test |
| 4 | Secure cookies | `__Host-` prefix, Secure, HttpOnly, SameSite=Lax, 8 h absolute, server-side session check on every request (restart or sign-out kills the session) | Host test asserts attributes |
| 5 | CSRF | Antiforgery middleware; sign-out is POST with antiforgery token; state-changing alert calls go from the server to the API with the user's bearer token (no ambient cookie authority at the API) | `Logout_requires_an_antiforgery_token` |
| 6 | No DEV fallback in production | `Mode` is explicit. `DevToken` refused at startup unless environment is Development. In Entra mode no DEV code path is registered. If DEV token is missing or expired, login fails (500/401), it does not sign in anonymously or try Entra | `Dev_token_mode_cannot_start_in_production...`, `Dev_login_without_a_token...`, `Dev_login_with_an_expired_token...` |
| 7 | DEV token handling | Read from an environment variable (service-private in the registry), never configuration; its claims are read unvalidated for **display only**; the API validates it on every call | `Unvalidated_jwt_reader...` |
| 8 | Authorization on every protected surface | Fallback policy requires an authenticated user; `/admin` needs Administrator; buttons hidden by role. The API enforces roles and scope on every call regardless (portal rank mirrors `Security.cs`) | Anonymous redirect test; `PortalRoles` tests |
| 9 | Roles | No new roles. Unknown role names get rank 0 (no capability) | `Role_rank_matches_the_api_model...` |
| 10 | No SQL access, no secrets in browser | No SQL package or connection string in the project; no signing key or client certificate is used by the portal (it is a client of the user API with bearer tokens) | Project file review |
| 11 | Private CA for DEV | Optional `Portal:Api:TrustedCaFile`: server certificate must chain to that CA and match the name; validation is never disabled. Revocation is not checked on that path (DEV CAs have no CRL) | Code review; smoke run against a self-signed API cert |
| 12 | Security headers | CSP (self only, no external hosts), X-Frame-Options DENY, nosniff, no-referrer | `Health_endpoint_is_anonymous_and_security_headers_are_set` |
| 13 | Rate limiting | Global fixed window per user or IP, 600 per minute, on top of the API's own limit | Code review |
| 14 | Input validation | Return URL must be local (no open redirect); query values URL-encoded; alert actions allow-listed; CSV cells neutralise formulas | `Return_url_must_be_local`, `Cells_are_escaped_and_formula_safe`, alert-action test |
| 15 | Audit logging | Sign-in, sign-out, and alert actions logged as `AUDIT` lines (user, action, target, never tokens) to Serilog. The API writes its own authoritative alert audit rows with the real actor | Code review |
| 16 | No sensitive data in logs | Failures log exception **type** only; URLs with queries and tokens are never logged | Code review |
| 17 | Obsolete or vulnerable packages | `Microsoft.Extensions.Validation` pinned to 10.0.16 because 10.0.13 carries GHSA-rqwp-67g9-2w53 (found by the repo's warnings-as-errors audit) | Build with `TreatWarningsAsErrors` passes |

## Findings and residual risks

1. **Entra access token lifetime (medium).** The token is not refreshed. When it expires the portal shows 401 banners and asks the user to sign in again. Refresh-token handling is a follow-up.
2. **In-memory session cache (low).** One node only; a restart signs everyone out. A second node would need a shared store.
3. **CSP `style-src 'unsafe-inline'` (low).** Required by MudBlazor's inline styles.
4. **DEV token in the service environment (accepted for DEV).** Readable by local administrators. DEV mode must not exist on production hosts; the startup guard enforces the environment name, not the host.
5. **Hub scope (info).** Scoped users cannot join `fleet`; the portal degrades to polling rather than widening anything.
6. **Not tested:** real Entra login, Windows service account permissions, IIS hosting, TLS configuration of the real DEV certificate.


## Addendum for 0.2.0-dev (self-review, not a penetration test)

New surface and how it is held:

| Item | Control | Verified how |
|---|---|---|
| `GET /devices`, `/events`, `/fleet/trends`, `/analytics/fault-trend` | `ScopeContext.VisibleAtmIds` on every query (region and vendor scope), Viewer policy like the rest of the read API | SQL tests written, **not executed**; code review |
| `GET /ingest/quarantine` | Supervisor policy; rows with no ATM only for unrestricted scope; read-only (no write path exists); returns metadata only because the table holds nothing else | policy test written, not executed |
| Database permission for quarantine | **Not granted.** The API's role has no SELECT on `evt.QuarantinedEvents`; endpoint returns 503. Script provided under `db/optional/`, needs approval | code review of `db/07_Security.sql` |
| Sort / filter inputs | allow-list, unknown values are 400; no raw column names reach SQL (EF translates fixed expressions); search text capped at 64 characters | unit tests executed |
| Hub `HeartbeatSeen`, `HealthChanged` | sent only to the existing status groups, so a scoped user cannot receive another scope's ATM; payload is terminal, region, time, sequence (heartbeat) and score/state (health); no hostnames, addresses or tokens | group-target test executed; scoped-user receipt **not tested end to end** |
| Portal pages | Quarantine page behind the Supervisor policy in the portal and again at the API; CSV exports go through the formula-injection-safe writer | component tests; existing CSV tests |
| Errors | an API failure is shown as a failure, never as an empty result | component tests |
| IIS verify script | read-only; token only through an environment variable, never printed; scans logs for JWT-shaped strings | syntax-checked, **not executed** |

Still open from the baseline review, unchanged: Entra sign-in not tested against a real tenant; access tokens are not renewed (session ends when the token expires); the session cache is in memory (one node; multi-node needs a distributed cache and persistent Data Protection keys); the DEV token mode gives every visitor the token's identity (Administrator in the lab), which is why the IP-address option and DEV mode are lab-only; rate limiting is per user at 600 requests/min and has not been load-tested.

Evaluation for multi-node (not built): distributed session store (SQL or Redis) keyed by the same random session id, Data Protection keys persisted to a shared store, sticky sessions or the SignalR backplane the API already supports. Decision needed before any production design.
