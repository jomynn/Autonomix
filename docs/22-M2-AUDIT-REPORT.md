# M2 report: independent audit, and backup

Written by the implementer. It is not an acceptance: an independent reviewer decides whether M2 holds.

Branch `claude/m2-independent-audit`, base `feature/m1-integrity-foundation`, first at `bfa880b`, with the fixes at `c19b670` merged in on 2026-12-31, [draft pull request 37](https://github.com/jomynn/Autonomix/pull/37). The order was ENH-005, 004, 017, 018; each was tested and pushed before the next began.

## State against the acceptance criteria in [docs/19](19-ENHANCEMENT-ASSESSMENT.md)

| Task | Commit | Criterion | State |
|---|---|---|---|
| ENH-005 | `41aa1bf` | The bundle verifies offline with a documented command and fails if any record, hash or the anchor is edited | Implemented. `GET /api/nodes/{id}/export`, `--verify-bundle`, "Export for audit" on the Map. Format and limits: [docs/23](23-AUDIT-BUNDLE.md) |
| ENH-004 | `c34c0bc` | `audit:read` reads the audit routes and gets 403 elsewhere; cannot start, approve, decide or write; each audit records who and which model; accepting needs the Owner | Implemented. The test reads the app's real route table, so a new route is refused until someone allows it |
| ENH-017 | `c551df9` | Reviewer and Auditor local by default; model in the evidence and on the Map's agent-run links | Implemented, **tried with simulated providers only** |
| ENH-018 | `95bf1c4` | A restore of the latest backup into an empty folder starts, passes the chain check and shows the source's counts | Implemented. `GET`/`POST /api/backup`, `--check-backup`, a button in Settings, backups by time (off). Steps: [docs/09](09-CONFIGURATION.md#backup-and-restore) |
| Self-review | `54d58be` | | See below |

The schema is unchanged (version 3). No package was added.

## Results

Run in a Linux VM with `AUTONOMIX_REQUIRE_DOCKER=1`, with the suite split into four parts that ran at the same time.

| When | Backend total | Passed | Failed | Skipped | Web |
|---|---|---|---|---|---|
| Baseline, `bfa880b` | 1091 | 1090 | 1 | 0 | 21 of 21 |
| After ENH-005 | 1155 | 1154 | 1 | 0 | 23 of 23 |
| After ENH-004 | 1171 | 1170 | 1 | 0 | 28 of 28 |
| After ENH-017 | 1184 | 1183 | 1 | 0 | 29 of 29 |
| After ENH-018 | 1242 | 1241 | 1 | 0 | 32 of 32 |
| After the self-review, `54d58be` | 1251 | 1250 | 1 | 0 | 32 of 32 |
| With the M1 fixes merged and the Owner's decisions done | 1299 | 1298 | 1 | 0 | 38 of 38 |

The one failure is the same each time and was there before any change: `OwnerSettingsConfigurationTests.A_save_that_fails_midway_keeps_the_previous_configuration`. The VM runs as root, and root ignores the read-only folder the test sets up. The test passed in the VM as an ordinary user at the baseline, and the backend job, which includes it, passed in CI for each of the four task commits.

`privacy_scan.py` and `check_pinned_actions.py` passed each time, with their self-tests.

### New tests, and that they failed first

The backend tests were run against stubs before the code was written.

| Tests | First run |
|---|---|
| `AuditBundleTests`, `AuditBundleApiTests` | 62 failed, 2 passed, of 64 |
| `AuditorAccessTests` | 12 failed, 4 passed, of 16 |
| `RoleModelTests` | 11 failed, 2 passed, of 13 |
| `BackupTests` | 58 failed, 0 passed, of 58 |
| `web/tests/saveFile.test.ts` | 1 failed |
| `web/tests/backup.test.ts` | 1 of 3 failed; the other two test text helpers that were written with them |
| `web/tests/audit.test.ts` | **No failing run was recorded**: written together with the code |
| Added in the self-review | 4 failed before the fixes. The three that start a write in the middle of a backup passed at once, so they were tried against broken code instead (below) |

Four protections were removed on purpose to see whether a test notices:

| Removed | Result |
|---|---|
| The lock that keeps other database writers out | The existing race test **still passed**. The new test fails |
| Holding evidence back while the files are copied | The existing race test **still passed**. The new test fails |
| The Owner-only rule for `/api/backup` | The test fails |
| The check of a Reviewer's model when a run starts | The test fails |

### Existing tests changed

- `BlobInventoryTests.DirectReaders`: one file longer (`BackupCheck.cs`), with a row in the table of [docs/20](20-M1-INTEGRITY-REPORT.md).
- `Support/FakeProvider.cs` (a helper): names itself as the provider when a step gives none, because a run now records it.

No test was removed, skipped or loosened.

### Also tried by hand

The app was started on an empty temporary folder and used in a browser: the Audit pages, a backup from Settings, and an export from the Map. There were no page errors. Both files passed their commands with exit code 0.

## What the self-review found

The whole diff was read again by the implementer, looking for ways around it. This is not an independent review.

| Found | Fixed by |
|---|---|
| A token name that looks like a credential was stored masked in the evidence and unmasked in the work item, so every later export of that node was refused | Masked in both |
| A damaged stored result gave a server error or an unclear message on export | `409` that names the work item |
| An empty entry in a backup manifest stopped `--check-backup` with an error | Reported as a failed check |
| An auditor's token could start many exports at once, each held in memory | One export at a time (no test of its own) |
| The tests did not prove the backup's locks | Tests that start a write at the exact moment |

## Decided by the Owner, 2026-12-31

| Decision | Done |
|---|---|
| `Review.RequireLocalModel` stays on by default (8 below) | Nothing to change |
| A bundle may hold records of other work (2 below); the web page must say so before the export | The Map asks first; if the answer is no, nothing is read. The `--verify-bundle` command and the API are unchanged |
| The default backup folder stays (12 below); Settings must warn when it is on the disk of the data, and also when that is not certain | `disk` in `GET /api/backup`, and a warning in Settings that goes away only for `different` |
| The nine findings in M1 may be fixed | Done on the M1 branch and merged here: [docs/20](20-M1-INTEGRITY-REPORT.md), "M1-R8" |

**How the disk is found.** On Linux from `/proc/self/mountinfo` and `/sys/dev/block`, through partitions, volumes and RAID down to whole disks. `different` is said only if every disk behind both folders is known and none is shared. A loop device, a network or memory file system, macOS and Windows give `unknown`, so the warning stays there even if the folder really is on another disk.

**Tests, red first.** `BackupDiskTests` (18 cases): 12 of the first 16 failed against a stub that always answered `different`; the two cases for NVMe drives were added with the code. `web/tests/saveFile.test.ts` and `web/tests/backup.test.ts`: both files failed to load, because the functions did not exist.

**Tried by hand** in a browser, on an empty temporary folder: the warning in Settings; an export refused (no request was sent) and then accepted (`--verify-bundle` gave 0); the button for a missing revocation record. With real mounts, `GET /api/backup` gave `same` for the default folder, `different` for a folder on a second virtual disk and `unknown` for one on a loop device.

## PROVISIONAL decisions, for the Owner

Each took the stricter choice and can be changed. Numbers 2, 8 and 12 are settled (above).

**Audit bundle**
1. A bundle with a masked record exits with 2, "not fully checked", not 0.
2. It holds every record between the node's first one and the checkpoint, **including records about other work**. Leaving them out would break the proof.
3. At most 50,000 records or 64 million characters; a larger one is refused.
4. Nothing is exported while the evidence check fails, or a stored result does not match its record.
5. A bundle cut short is "failed" (1); another kind of file or a newer version is "not carried out" (2). A kept checkpoint outside the bundle's range is 2.

**Auditor**

6. Exports and audit reads are not recorded in the evidence.
7. A stored token that mixes `audit:read` with another scope is refused everywhere.

**Models**

8. `Review.RequireLocalModel` is on. **A Reviewer that uses a cloud model today is refused** until you turn it off. The app still starts.
9. "Local" includes addresses in a private network, as before.
10. Developer and General agents keep a cloud fallback that the Owner configured with `AllowCloud`; an existing test requires it. Reviewer and Auditor never use it.

**Backup**

11. None is made if the checkpoint, the high-water file or the evidence tail is unusable. If the evidence check fails for another reason, the backup is made but marked, and never passes.
12. The default folder is `backups` in the data folder, which does not help if that disk is lost. Set `Backup.Folder` to another disk.
13. Unfinished folders are shown, not deleted. A failed backup by time is tried again after an hour.

## API change

`GET /api/nodes/{id}`: `model` on an agent run is replaced by `models[]`, `askedModel` and `modelRecorded`. The old field was the agent's present setting, not the model that was used.

## Not run

- **No real model.** The VM has no Ollama. Which model answered, the refusal of an Ollama reply that came from a remote host, and the failure of an unreachable model were tested with simulated providers.
- Windows and macOS. Folder rights and the flush to disk were tried on Linux only.
- A power cut. A killed process was tested; a lost disk cache was not.
- A database of many gigabytes. Writers wait while it is copied and fail after 30 seconds.
- A full disk during a backup. A failure at each stage was simulated.

## Limits

- A bundle or a backup that was made again as a whole is found only with something kept elsewhere: an exported checkpoint, or for a backup also its `backup_created` record.
- Masking works by pattern. Read a bundle before you give it to someone.
- The evidence shows what was recorded, not that a model was right. A model's "pass" is still no evidence, only a verified merge unlocks waiting work, and only the Owner accepts.
- A backup holds no Owner token, provider keys, settings, repositories or worktrees. It is not encrypted. Access tokens revoked after it was made are active again after a restore.
- Model calls that review kickoff documents are not agent runs and are not recorded as such.

## Problems outside this work

Seen while reading the M1 code. All were then reproduced with a failing test and fixed on the M1 branch ([docs/20](20-M1-INTEGRITY-REPORT.md), "M1-R8"):

| Place | Concern |
|---|---|
| `AutonomixDb.cs` | A work item may stay stuck if a request is cut off while saving |
| `TaskService.cs` | A race when a task is cancelled |
| `McpService.cs` | Disabling a server may not be stored |
| `AccessTokens.cs` | A revoke may be lost if its request is cancelled |
| `SafeFs.cs` | Unreadable files are left out silently; folders are missed on some file systems; unusual folder names stop a verification |
| `ApiApp.cs` | A slow client may hold up events |
| `Access.tsx` | No way in the UI to write a missing record |

## Do it again

```sh
git switch claude/m2-independent-audit
docker pull python:3.13-alpine
(cd web && npm ci && npm run build && npm test)
AUTONOMIX_REQUIRE_DOCKER=1 dotnet test tests/Autonomix.Tests
python3 scripts/privacy_scan.py --self-test && python3 scripts/privacy_scan.py
python3 scripts/check_pinned_actions.py --self-test && python3 scripts/check_pinned_actions.py
```

Run the web build first and not at the same time as `dotnet`, and not as root. One part only: `--filter "FullyQualifiedName~BackupTests"`.
