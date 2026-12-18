# Phase 20 lab test pack (DEV lab only)

Lab: server DESKTOP-8FPJU0L, ATM DN200V-LAB01, AgentSite 5001 (HTTPS), UserSite 5002, Web 5003.

**Rules for this run.** Use test data only. Do not point any root at a real journal folder. Do not run anything on a production ATM. Hardware reset and reboot are not part of this pack: they are not in the catalogue and must stay out of it. Stop at the first FAIL, write down what you saw, and send it back before going on.

**Status.** None of these steps has been run by anyone yet. Expected results below come from the code and its unit tests, not from a lab. A FAIL here is useful information, not a mistake.

Files in `files/`: `pull-test.log`, `push-test.txt`, `ej-block-1.txt`, `ej-block-2.txt`, and `SHA256SUMS.txt`. All contain test text only. The card number `4111111111111111` is a public test number, not a real card. Git may change line endings when you copy the files, so compute the hash on the machine where the file ends up (`Get-FileHash <file> -Algorithm SHA256`) and use that value, not the one in `SHA256SUMS.txt`.

## Optional helper: ATM360-LabPack.exe

`tools/ATM360.LabPack` builds a small console program that does the repetitive parts for you (double-click for a menu, or use the commands). It writes only inside the folders you give it, never deletes or overwrites a file, and its API checks are read-only GET requests with TLS validation left on. It is unsigned, so Windows SmartScreen may warn; if your policy does not allow running it, build it from source (`dotnet publish tools/ATM360.LabPack -c Release -r win-x64 --self-contained`) or do the steps by hand. Every run saves its output to a `lab-pack-results-*.txt` file in the current folder; attach those to your results.

| Menu or command | What it does | Helps with |
|---|---|---|
| 1 `prepare-atm --root C:\ATM360Lab` | Creates `Logs`, `Inbox`, `EJ` and `Logs\pull-test.log` (run on the ATM) | A2 |
| 2 `prepare-server --root D:\ATM360\lab --key-file D:\ATM360\ej-access.key` | Creates `outbound`, `transfers`, `upload-files\push-test.txt` and, if missing, the EJ audit key file (run on the server) | A3, L10 |
| 3 / 4 `ej-append --block 1` / `--block 2` | Appends the test EJ block to `EJ\TEST.jrn` | L14, L16 |
| 5 `check-files --root C:\ATM360Lab` | Checks the pull source, the pushed file's content and hash, leftover `.part` files, the journal | L07, L11, L12, L17 |
| 6 `scan-logs <folder>...` | Searches log folders for the test text and `4111`; any hit is a FAIL | L20 |
| 7 `api --url https://<server>:<port>` (token in `ATM360_LAB_TOKEN`) | Reads the catalogue (no reset, reboot or shell type enabled), both audit chains, the push library, transfers and EJ sources | L02, L05, L20 |

## A. Before you start

| # | Do this | Check |
|---|---|---|
| A1 | Back up the ATM360 database. Restore the backup to a **copy** and do the SQL steps on the copy first. | Copy opens and the app can point at it |
| A2 | Create folders on DN200V-LAB01: `C:\ATM360Lab\Logs` (put `pull-test.log` in it), `C:\ATM360Lab\Inbox` (empty), `C:\ATM360Lab\EJ` (empty). | Folders exist |
| A3 | Create the push library folder on the server: `D:\ATM360\lab\outbound` (empty). Create the transfer store `D:\ATM360\lab\transfers`, the EJ store `D:\ATM360\ej`, and an audit key file `D:\ATM360\ej-access.key` holding 32 or more random bytes (raw file or Base64 text). Only the API service account may write to these. | Folders and file exist |
| A4 | Server settings (add to the API's configuration): see section B. | API starts |
| A5 | Agent settings on DN200V-LAB01: see section C. Restart the agent service. | Agent shows online |
| A6 | Accounts: one **Operator**, two **Supervisors**, and one of the Supervisors also granted **EjReader** (same claim that carries the role names, value exactly `EjReader`). Administrator does not include it. | Four sign-ins work |

## B. Server settings

```json
{
  "RemoteOperations": {
    "Enabled": true,
    "EnabledCommandTypes": [ "diag.hostname", "diag.ipconfig", "diag.systeminfo", "diag.sc.query", "diag.wmi", "diag.processes", "file.pull", "file.push" ]
  },
  "FileTransfer": { "Enabled": true, "StorePath": "D:\\ATM360\\lab\\transfers", "OutboundPath": "D:\\ATM360\\lab\\outbound", "MaxFileMegabytes": 50 },
  "Ej": { "Enabled": true, "StorePath": "D:\\ATM360\\ej", "KeyId": "ej-1", "AccessAuditKeyFile": "D:\\ATM360\\ej-access.key", "MaxDownloadMegabytes": 20 }
}
```

Keep any other `RemoteOperations` settings you already have (audit key file, signing certificate). `EnabledCommandTypes` must not contain `device.reset` (it only simulates and is out of scope for this pack), `os.reboot` or anything not listed here.

## C. Agent settings (DN200V-LAB01)

Based on `deploy/remote-operations/appsettings.Agent.RemoteOperations.example.json`:

```json
"FileTransfer": { "Enabled": true, "Roots": [
  { "RootId": "Logs",  "Path": "C:\\ATM360Lab\\Logs",  "MaxFileMegabytes": 50, "AllowWrite": false },
  { "RootId": "Inbox", "Path": "C:\\ATM360Lab\\Inbox", "MaxFileMegabytes": 50, "AllowWrite": true }
], "ChunkKilobytes": 512 },
"Ej": { "Enabled": true, "Roots": [ { "RootId": "EJ1", "Path": "C:\\ATM360Lab\\EJ", "Pattern": "*.jrn" } ], "Boundary": "Line", "MaskPan": true, "Interval": "00:00:10", "MaxSpoolMegabytes": 200 }
```

Only `Inbox` is writable. `MaskPan` must stay `true`.

## D. Tests

Record each in `lab-results-template.csv`. "Evidence" means a screenshot or a pasted result.

| Id | Do this | Expected |
|---|---|---|
| L01 | On the **copy** of the database apply `db/32_RemoteOps_EJ.sql`, then `db/35_EjBatch.sql`: `sqlcmd -S <server> -b -I -v DatabaseName=<copy> -i <file>`. Run each a second time. | Both finish with no error, also on the second run. Tables `ej.Batch`, `ej.AccessAudit`, `ops.FileTransfer` exist. Then point the API at the copy. |
| L02 | Open `GET /api/v1/operations/catalogue`. | Only the eight types you enabled show `enabled: true`. `device.reset` is listed (it only simulates) but must show `enabled: false`. There is no `os.reboot` and no shell or command type. |
| L03 | As Operator, request `diag.hostname` for DN200V-LAB01 with a reason. | Reaches Completed. An evidence bundle exists. Output is the ATM's host name. |
| L04 | Repeat L03 for `diag.ipconfig`, `diag.systeminfo`, `diag.sc.query`, `diag.wmi`, `diag.processes`. Note each one that fails. | Each completes with readable output. These Windows commands have never run before, so note any that differ. |
| L05 | Call `GET /api/v1/operations/audit/verify` as a Supervisor. | `valid` (ok true). |
| L06 | As a Supervisor, request `file.push` (L11) and try to approve your own request. | The Approve button is hidden and the server refuses. |
| L07 | **file.pull.** As Operator or Supervisor request `file.pull` with `name` = `Logs/pull-test.log`. Approve if asked. | Completed. `/remote-ops/transfers` shows ATM to server, Completed, with the SHA-256 beginning like the file's. The server's `D:\ATM360\lab\transfers\received` holds one file named by the transfer id. |
| L08 | On `/remote-ops/transfers` use Download on that row (needs Supervisor). | A file downloads and its SHA-256 equals the original. The audit chain gains a `TransferDownloaded` entry. |
| L09 | Request `file.pull` with `name` = `Logs/..\x`, then `Logs/a.exe`, then `Other/x.log`. | Each is refused when you submit, or fails with a clear reason. Nothing is copied. |
| L10 | **Library.** As Supervisor open `/remote-ops/transfers`, Push library, and upload `push-test.txt`. Then try again with the same name, then `setup.exe`. | First upload is added and shows a SHA-256. Same name again: refused, "never overwritten". `setup.exe`: refused. The file in `D:\ATM360\lab\outbound` is unchanged. Note the SHA-256 shown. |
| L11 | **file.push.** Request `file.push` with `name` = `Inbox/push-test.txt`, `source` = `Outbound/push-test.txt`, `sha256` = the value from L10. | The request is Critical and needs two approvals. The requester cannot approve it. After two other approvals it Completes and `C:\ATM360Lab\Inbox\push-test.txt` exists with the same hash. |
| L12 | Repeat L11 exactly. | Fails: the file exists, nothing is overwritten. |
| L13 | Upload `push-test.txt` again under the name `push-test2.txt`. Request a push of it with its correct hash and get it approved. **Before it runs**, change the server file `outbound\push-test2.txt` (add a space). | Transfer fails with the hash-mismatch reason. Nothing is written to Inbox. If the push runs before you can edit it, note that and skip. |
| L14 | **EJ.** Copy `ej-block-1.txt` to `C:\ATM360Lab\EJ\TEST.jrn`. Wait 30 seconds. Open `/ej`. | The page lists DN200V-LAB01 / EJ1 / TEST.jrn with 1 or more batches and no gaps. |
| L15 | Run the check query below (E1) on the copy. | One row per batch in `ej.Batch`, sequence 1 upward, `Masked` = 1. |
| L16 | Append `ej-block-2.txt` to `TEST.jrn`. Restart the API service, then the agent service. Wait 30 seconds. | New batches continue the sequence. No sequence appears twice (query E2). The `/ej` page shows no gap. |
| L17 | Check `C:\ATM360Lab\EJ\TEST.jrn`. | Present and unchanged except for what you appended. The agent never deletes or edits it. |
| L18 | Sign in as the Supervisor **without** `EjReader`, open `/ej`. Then sign in as the one **with** it. | First has no Download button. Second sees Download on the row. |
| L19 | As the `EjReader`, click Download, leave the reason empty, press Download. Then give reason `Lab test L19`, range 1 to the last batch. | Empty reason is refused with a message. With a reason a text file downloads. Check its contents: the test card lines show `************1111` and `**** **** **** 1111`; the line with `1234567890123456` is unchanged; no unmasked `4111` run appears. |
| L20 | Run E3 on the copy, then call `GET /api/v1/ej/access-audit/verify` as a Supervisor. Also search the API and agent logs for the text `ATM360 EJ test record` and for `4111`. | E3 shows one `Download` row with your name, ATM id and a reason containing `Lab test L19` and `EJ1/TEST.jrn`. Verify returns ok true. The log search finds **nothing**. |

## E. Check queries (run on the copy; not yet run on SQL Server)

```sql
-- E1: batches
SELECT TerminalId, RootId, SourceFileName, Sequence, StartOffset, EndOffset, Masked, GapBefore, ReceivedUtc
FROM ej.Batch ORDER BY Sequence;

-- E2: duplicates (must return no rows)
SELECT AtmId, RootId, SourceFileName, Sequence, COUNT(*) AS Copies
FROM ej.Batch GROUP BY AtmId, RootId, SourceFileName, Sequence HAVING COUNT(*) > 1;

-- E3: access audit
SELECT Seq, AtUtc, Actor, Action, AtmId, Reason FROM ej.AccessAudit ORDER BY Seq;

-- E4: transfers
SELECT TOP 20 TransferId, Direction, RootId, RelativeName, State, SizeBytes, Sha256, Error FROM ops.FileTransfer ORDER BY StartedUtc DESC;
```

## F. What to send back

1. `lab-results-template.csv` filled in. Mark any step you skipped as SKIP with the reason.
2. For each FAIL: what you did, what you saw, and the exact message or log line.
3. Screenshots of `/ej`, `/remote-ops/transfers` and the Download panel.
4. The output of E1 to E4 (the Reason column may be shown; there must be no journal text in it).
5. The downloaded journal file from L19 and the result of the log search in L20. Delete the file afterwards.
6. Note the Windows and SQL Server versions, and how long each step took if anything felt slow.

## G. Stop and roll back

Set `Ej:Enabled`, `FileTransfer:Enabled` and `RemoteOperations:Agent:Ej:Enabled` to `false`, empty `EnabledCommandTypes`, restart the API and the agent. Details and the database rollback scripts are in `PHASE-20-03-DEPLOY-VERIFY-ROLLBACK.md`. Delete the test files, the encrypted store under `D:\ATM360\ej` and `D:\ATM360\lab` when you finish, unless someone needs them.

## H. Things this pack does not cover

Hardware reset and reboot (needs the Diebold Nixdorf specialist's approved procedure), real vendor journal formats, other vendors (NCR, Hyosung, GRG, OKI), large files and load, and any production system.
