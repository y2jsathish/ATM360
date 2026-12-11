# DevOps pipeline, versioning and artifacts

Phase 19, PR 5. Two equivalent pipelines are provided: GitHub Actions (`.github/workflows/`) and Azure DevOps (`azure-pipelines.yml`). Both call the same PowerShell scripts, so the logic is tested once (offline) and the pipelines stay thin. **Neither pipeline has been run on its platform by the author.** They are valid YAML and every script they call has offline tests; the first run will probably need small fixes.

## 1. Flow

```mermaid
flowchart LR
  PR["Pull request"] --> CI["CI: script tests (Linux) + build and test (Windows)"]
  CI --> M["main"]
  M --> TAG["Tag v<VERSION>"]
  TAG --> REL["Release build: tests, New-ReleaseLayout.ps1"]
  REL --> SIGN["SIGN (not provided)"]
  SIGN --> ART["Artifacts + RELEASE-MANIFEST + SHA256SUMS"]
  ART --> LAB["Deploy LAB"]
  LAB --> UAT["Deploy UAT (approval)"]
  UAT --> PRD["Deploy PRODUCTION (approval + change window)"]
```

| Stage | GitHub Actions | Azure DevOps | What it does |
|---|---|---|---|
| Script tests | `ci.yml` job `scripts` (Ubuntu) | stage Build, step "Deployment script tests" | Runs every `deploy/**/tests/Test-*.ps1` (52 offline tests across the five packages) |
| Build and test | `ci.yml` job `build-test` (Windows) | stage Build | `dotnet restore/build/test ATM360.sln` with the computed version |
| Build pipeline | `release.yml` (on tag) | stage Build | Adds WiX, runs `New-ReleaseLayout.ps1`, uploads the artifact |
| Release pipeline | `deploy.yml` (manual) | stages DeployLab, DeployUat, DeployProduction | Downloads the release, verifies hashes, runs the deployment on the target, with environment approvals |

## 2. Versioning

- One SemVer for all artifacts. `deploy/VERSION` holds the base of the next release (`0.0.0-dev` today); change it in a reviewed commit.
- `deploy/Get-Version.ps1`: **CI** gives `<base>-ci.<run>`; **Release** requires the tag to be exactly `v<base>`, so a release cannot carry a number nobody reviewed. `MsiVersion` is `major.minor.patch` (Windows Installer ignores a fourth field and pre-release tags).
- The version reaches the binaries through `-p:Version=...` on `dotnet build` and `dotnet publish`. No project file or `Directory.Build.props` was changed, so a local build without the flag keeps its old version.
- Pre-release tags (`-rc.N`) are published as GitHub pre-releases and may be deployed to LAB and UAT; production takes a release without a tag suffix. `-ci.N` builds are never deployed beyond DEV.
- The database has no schema version table (the platform never alters its own schema). The release version is recorded in the deployment journal and in the package; a `SchemaVersion` row would be a product change and is left as a recommendation.

## 3. Artifact structure

```
artifacts/<version>/
  database/ATM360-database-<version>.zip
  dev/ATM360-dev-<version>.zip
  lab/ATM360-lab-<version>.zip                   staged tree (installs without an MSI)
  lab/ATM360-lab-<version>-win-x86.msi (+ .sha256)
  server/ATM360-server-<version>.zip
  server/ATM360-server-<version>-win-x64.msi (+ .sha256)   file layout only
  RELEASE-MANIFEST.json   name, kind, size, SHA-256 per artifact, commit, "signed": false
  SHA256SUMS.txt          every file, including the staged trees
  RELEASE-NOTES.md        commits since the previous tag
artifacts/packages/
  ATM360-upgrade-<from>-to-<to>.zip   ATM360-rollback-<from>-to-<to>.zip   ATM360-offline-<version>.zip
```

A version is built once: `New-ReleaseLayout.ps1` refuses to overwrite an existing folder. Keep every released layout (and its manifest) in the artifact store, because upgrade and rollback packages are computed from two manifests.

## 4. Environments and gates

| Environment | Gate | Notes |
|---|---|---|
| DEV | none | Developer package; never from a pipeline |
| LAB | A person starts the deploy workflow | Self-hosted runner inside the lab network |
| UAT | Required reviewers on the environment | Production-shaped; prove upgrade and rollback here first |
| PRODUCTION | Required reviewers (change manager and operations), change window, UAT green | `dry_run` defaults to true in `deploy.yml`; deploy runs on a runner inside the production network |

The deploy workflow only verifies the release and runs the **database** step directly. For server nodes it prints the command, because thumbprints and gMSA names are node-specific and must not live in a repository. The runbook gives the exact commands.

## 5. Secrets and signing

- The pipelines use **no secrets**: connections are Windows integrated, certificates live in the machine store, the Redis connection string is a machine environment variable. A test fails if a pipeline file references `secrets.*` or a literal password.
- **Signing is a gap, on purpose.** Every pipeline has a marked place for it. Until it is filled, `RELEASE-MANIFEST.json` says `"signed": false`. ATM application-control policies usually require signed binaries; do not copy unsigned executables to an ATM.
- Supply chain: pin actions by SHA in your own copy of the workflows, and save `dotnet list package --include-transitive` with each release if your policy needs an SBOM (no SBOM is generated).

## 6. Tests that need SQL Server

`ATM.Api.Tests` and others use the database when `ATM360_TEST_SQL` is set (and `ATM360_TEST_APP_SQL` for a least-privilege login); otherwise they skip. The pipelines do **not** run them. To run them: create a throw-away database with `deploy/dev/Setup-DevWorkstation.ps1`, set the variable to its connection string, run `dotnet test tests/ATM.Api.Tests`. A SQL service container job is a sensible next addition once the first pipeline run is green.

## 7. Run it locally

```powershell
pwsh deploy/Get-Version.ps1 -Mode CI -BuildNumber 1
pwsh deploy/installers/New-ReleaseLayout.ps1 -Version 1.0.0-ci.1 -SkipMsi -DryRun
pwsh deploy/installers/New-ReleaseLayout.ps1 -Version 1.0.0-ci.1 -SkipMsi          # needs the .NET 10 SDK on Windows
Get-ChildItem deploy -Recurse -Filter Test-*.ps1 | Where-Object FullName -match 'tests' | ForEach-Object { pwsh -NoProfile -File $_.FullName }
```

## 8. Verified and not verified

**Verified** (PowerShell 7.4 on Linux): `deploy/installers/tests/Test-Release.ps1` (10 tests): version rules and tag check; manifest kinds, hashes and the unsigned flag; upgrade and rollback plan order; plan packages contain only changed artifacts, verify, and tampering is caught; the rollback package carries the older artifacts; offline package prerequisites and verifier; release layout dry run and no-overwrite; the four pipeline files are valid YAML with the intended gates (tag check, draft release, environment gate, `dry_run` default true, no secrets); the server MSI source is well-formed and file layout only.

**Not verified:** any run on GitHub Actions or Azure DevOps (action versions, runner images, `setup-dotnet` for .NET 10, `gh release` flags, environment approval setup); `dotnet build/test/publish` (no SDK here); WiX builds; signing; self-hosted runner networking.
