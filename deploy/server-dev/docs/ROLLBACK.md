# Rollback procedure

1. **Code only (normal case).** `scripts\Rollback-ATM360Server.ps1 -Site Both` stops each service, repoints `C:\ATM360\<site>\current` (a directory junction) at the previous release folder, copies the current configuration into it and starts it. Releases are immutable and the last three are kept. `-Version <x>` picks a specific one. Then run `Verify-ATM360Server.ps1`.
2. **Database.** Upgrade scripts are additive, so the previous release runs against the new schema. Restore only if the schema change itself is the problem: `Rollback-ATM360Server.ps1 -RestoreDatabase -SqlServer <s> -BackupFile <the file the install printed> -ConfirmDatabaseName ATM360`. This stops both sites, overwrites the database with the backup and loses everything written since. A first install has no backup: drop the database and start again.
3. **Take it off the machine.** `Rollback-ATM360Server.ps1 -Uninstall` deletes the two services and the firewall rules. It leaves files, certificates and the database in place.
4. **Agents.** Nothing to roll back on the ATM: with the server down the agent buffers events in its journal and delivers them in order, without duplicates, when the server returns. To stop reporting, disable `Transport:Enabled` in the agent configuration.

Dry-run any of these with `-DryRun`.
