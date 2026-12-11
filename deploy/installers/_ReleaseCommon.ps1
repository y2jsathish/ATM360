# Shared helpers for release layout, offline, upgrade and rollback packages. Dot-source it.
Set-StrictMode -Version Latest

function New-ReleaseManifest {
    param([Parameter(Mandatory)][string]$LayoutRoot, [Parameter(Mandatory)][string]$Version, [string]$Commit = '', [string]$Previous = '')
    $files = Get-ChildItem -LiteralPath $LayoutRoot -Recurse -File | Where-Object { $_.Name -notin 'RELEASE-MANIFEST.json', 'SHA256SUMS.txt' -and $_.Extension -in '.zip', '.msi' }
    $arts = foreach ($f in $files | Sort-Object FullName) {
        $rel = $f.FullName.Substring($LayoutRoot.Length).TrimStart('\', '/').Replace('\', '/')
        if (@($rel -split '/').Count -ne 2) { continue }   # only the top-level files of each kind folder; the staged trees inside also hold copies
        $kind = switch -Wildcard ($f.Name) { 'ATM360-database-*' { 'database'; break } 'ATM360-dev-*' { 'dev'; break } 'ATM360-lab-*.msi' { 'lab-msi'; break } 'ATM360-lab-*' { 'lab'; break } 'ATM360-server-*.msi' { 'server-msi'; break } 'ATM360-server-*' { 'server'; break } default { 'other' } }
        [ordered]@{ name = $f.Name; path = $rel; kind = $kind; bytes = $f.Length; sha256 = (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLower() }
    }
    [ordered]@{ version = $Version; previousVersion = $(if ($Previous) { $Previous } else { $null }); builtUtc = [DateTime]::UtcNow.ToString('o'); commit = $Commit; signed = $false; artifacts = @($arts) }
}

# Compares two manifests: which artifact kinds changed between versions (by SHA-256). Kinds that cannot differ by content alone (version is stamped in) are
# reported as changed whenever a hash differs, which is the safe direction: more steps, never fewer.
function Compare-ReleaseManifests($From, $To) {
    $fromByKind = @{}; foreach ($a in @($From.artifacts)) { $fromByKind[$a.kind] = $a }
    foreach ($a in @($To.artifacts)) {
        $old = $fromByKind[$a.kind]
        [pscustomobject]@{ Kind = $a.kind; Name = $a.name; Changed = ($null -eq $old -or $old.sha256 -ne $a.sha256); New = ($null -eq $old) }
    }
}

# Ordered plan for an upgrade or a rollback. Every step names the command and how to check it. Rollback is the upgrade in the other direction with
# files first and the database last (only if the schema change itself is the problem).
function New-ReleasePlan {
    param([Parameter(Mandatory)][ValidateSet('Upgrade', 'Rollback')][string]$Direction, [Parameter(Mandatory)][string]$FromVersion, [Parameter(Mandatory)][string]$ToVersion, $Changes)
    $changed = @($Changes | Where-Object Changed | ForEach-Object Kind)
    $steps = New-Object System.Collections.Generic.List[object]
    function Add($phase, $title, $cmd, $check, $undo) { $steps.Add([ordered]@{ n = $steps.Count + 1; phase = $phase; title = $title; command = $cmd; verify = $check; ifItFails = $undo }) }
    if ($Direction -eq 'Upgrade') {
        Add 'Before' 'Confirm the current version is healthy and a restore has been proven recently' '.\Verify-Atm360Server.ps1 ; sql\Test-Restore.ps1 (last run date recorded)' 'No FAIL rows; a restore test within 30 days' 'Do not start. Fix first.'
        Add 'Before' 'Announce the change window and check the change freeze calendar (Fleet change management)' 'Change request approved; no freeze window' 'Approval recorded' 'Do not start.'
        if ('database' -in $changed) {
            Add 'Database' "Back up and upgrade the database to $ToVersion" ".\Deploy-Database.ps1 -Mode Upgrade -Environment <env> -Server <sql> -BackupFile <path>\ATM360-pre-$ToVersion.bak" 'Validate-Database.ps1 shows no FAIL' "Stop. Rollback-Database.ps1 restores the backup (stop all sites first)."
        } else { Add 'Database' 'No database package change: skip, but still run Validate-Database.ps1' '.\Validate-Database.ps1 -Server <sql>' 'No FAIL rows' 'Investigate before continuing.' }
        if ('server' -in $changed -or 'server-msi' -in $changed) {
            Add 'Server' 'Upgrade the user site, ONE node at a time' ".\Install-Atm360Server.ps1 -PackagePath <server pkg> -Site User -Environment <env> -ParametersFile <file> ... (node 1, verify, then node 2)" 'Verify-Atm360Server.ps1 -Site User passes; /health/ready 200; dashboard live' "Rollback-Atm360Server.ps1 -Site User on that node"
            Add 'Server' 'Upgrade the agent site(s) LAST' '.\Install-Atm360Server.ps1 ... -Site Agent' 'Verify-Atm360Server.ps1 -Site Agent -ProbeCertificateThumbprint <probe>; heartbeats continue' 'Rollback-Atm360Server.ps1 -Site Agent'
        }
        if ('lab' -in $changed -or 'lab-msi' -in $changed) {
            Add 'ATM / lab' 'Roll the agent out in waves (lab machines first, then pilot ATMs, then the rest) using your software distribution tool' '.\Install-Atm360Lab.ps1 -MsiPath <msi> -TerminalId <id> -Vendor <v> ...' 'Verify-Atm360Lab.ps1 passes on each machine; terminal heartbeat on the server' 'Rollback-Atm360Lab.ps1 on that machine; pause the wave'
        }
        Add 'After' 'Run the smoke tests (GO-LIVE-CHECKLIST.md) and record the result against the change' 'GO-LIVE-CHECKLIST.md, smoke tests' 'All smoke tests pass' 'Roll back per RUNBOOK.md'
    } else {
        Add 'Before' 'Decide: is the problem the application release or the schema? Rolling back files is cheap; restoring the database loses data written since the backup' 'Change owner decision, recorded' 'Decision recorded' 'n/a'
        if ('server' -in $changed -or 'server-msi' -in $changed) {
            Add 'Server' 'Roll back the agent site(s) first, then the user site nodes one at a time' '.\Rollback-Atm360Server.ps1 -Site Agent ; .\Rollback-Atm360Server.ps1 -Site User (per node)' 'Verify-Atm360Server.ps1 passes; /health/ready 200' 'Reinstall the previous server package with Install-Atm360Server.ps1'
        }
        if ('lab' -in $changed -or 'lab-msi' -in $changed) {
            Add 'ATM / lab' 'Roll back the agent on machines that received it, newest wave first' '.\Rollback-Atm360Lab.ps1 (per machine)' 'Verify-Atm360Lab.ps1 passes' 'Reinstall the previous MSI by hand'
        }
        Add 'Database' 'Only if the schema change is the problem: stop ALL sites and agents, restore the pre-upgrade backup' ".\Rollback-Database.ps1 -Server <sql> -BackupFile <pre-upgrade .bak> -ConfirmDatabaseName <db>" 'Validate-Database.ps1 no FAIL; run the audit chain job' 'Restore from the previous full chain; escalate'
        Add 'After' 'Smoke tests, then record what failed in the change record' 'GO-LIVE-CHECKLIST.md, smoke tests' 'All pass' 'Escalate'
    }
    [ordered]@{ direction = $Direction; from = $FromVersion; to = $ToVersion; changed = $changed; steps = $steps.ToArray() }
}

function ConvertTo-PlanMarkdown($Plan) {
    $l = New-Object System.Collections.Generic.List[string]
    $l.Add("# $($Plan.direction): $($Plan.from) to $($Plan.to)"); $l.Add('')
    $l.Add("Artifacts that changed: $(if ($Plan.changed) { $Plan.changed -join ', ' } else { 'none' }). Run each step in order; do not start the next until the check passes.")
    foreach ($s in $Plan.steps) { $l.Add(''); $l.Add("## $($s.n). [$($s.phase)] $($s.title)"); $l.Add("- Command: ``$($s.command)``"); $l.Add("- Check: $($s.verify)"); $l.Add("- If it fails: $($s.ifItFails)") }
    $l -join "`n"
}
