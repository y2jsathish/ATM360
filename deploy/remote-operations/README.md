# Remote operations deployment package

Unverified templates. Nothing here has been run on Windows, SQL Server or a real ATM.

## SQL order
`db/18_RemoteOperations.sql`, then `db/19_SelfHealing.sql`, then `db/20_VynamicView.sql` (after scripts 1 to 17). Then `deploy/sql/Verify-Deployment.sql`.

## Files
| File | Purpose |
|---|---|
| `appsettings.RemoteOperations.example.json` | API section, everything off or minimal |
| `appsettings.Agent.RemoteOperations.example.json` | Terminal section |
| `Set-Atm360AgentRecovery.ps1` | SCM recovery and failure flag (needed for agent self-restart) |

## Steps
1. Copy and edit the examples. Do not put secrets in them; integration secrets go in the secret store by name.
2. Run the SQL scripts and the verify script.
3. Follow the administrator guide section 3 (staged enablement).
4. Deploy the agent with `deploy/windows/Install-Atm360Agent.ps1`, then run `Set-Atm360AgentRecovery.ps1` as administrator.
