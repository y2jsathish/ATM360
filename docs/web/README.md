# ATM360 Web monitoring portal

Browser-based, read-mostly monitoring for the ATM360 fleet. A .NET 10 Blazor Web App (`src/Web/ATM360.Web`) that calls the **existing** ATM360 REST API and SignalR hub; it has no database access and re-implements no ATM360 business logic.

| Document | Content |
|---|---|
| [01-ARCHITECTURE-ASSESSMENT](01-ARCHITECTURE-ASSESSMENT.md) | What exists, how the portal fits, phase status |
| [02-API-CAPABILITY-MATRIX](02-API-CAPABILITY-MATRIX.md) | Which API call feeds which page |
| [03-API-GAPS](03-API-GAPS.md) | Missing backend capabilities and proposed extensions |
| [04-METRICS](04-METRICS.md) | Definitions of availability, MTBF, MTTR, attention |
| [05-SECURITY-REVIEW](05-SECURITY-REVIEW.md) | Controls, evidence, residual risks |
| [06-TEST-REPORT](06-TEST-REPORT.md) | What was tested, at which level, what was not |
| [07-COMPLETION-REPORT](07-COMPLETION-REPORT.md) | Status against the brief, known limitations |
| [deploy/web-dev](../../deploy/web-dev/docs/README-INSTALL.md) | DEV package, install, verify, roll back |

## Run locally (development)

```bash
export ATM360_TOKEN=<DEV bearer token for your DEV API>
export ASPNETCORE_ENVIRONMENT=Development
dotnet run --project src/Web/ATM360.Web \
  --urls https://localhost:5003 \
  --Portal:Api:BaseUrl=https://<api-host>:5002/ --Portal:Auth:Mode=DevToken
dotnet test tests/ATM360.Web.Tests
```

DevToken mode only starts when `ASPNETCORE_ENVIRONMENT=Development`. Any other environment requires `Portal:Auth:Mode=Entra` with Authority, ClientId and ApiScope.

## Pages

Overview, Fleet Monitoring, ATM Details, Hardware Devices, Cash Monitoring, Alerts (acknowledge and resolve for Operator and above), Events, Analytics, Reports (CSV), Administration (read-only, Administrator), System Health.
