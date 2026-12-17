# M1 Integrity Foundation: report for the independent auditor

Branch `feature/m1-integrity-foundation` (worktree `Autonomix-m1`), based on `main` at `1ad066d`. Draft pull request #28, **not merged**. The branch changes behaviour at startup and in the database schema; it has **not been run against the real data folder**, only against temporary folders and one fixture.

**This report does not say M1 is verified.** It states what was done, how each part was tested, what is known to be missing, and how to reproduce every claim. Whether M1 is verified is for the auditor to decide.

## Reproduce

```
git checkout feature/m1-integrity-foundation
(cd web && npm ci && npm run build && npm test)        # Node 22 or newer; Node 20 cannot run the .ts tests
AUTONOMIX_REQUIRE_DOCKER=1 dotnet test tests/Autonomix.Tests   # Docker must be running
```

Last local run on the final commit of this report: backend 744 passed, 0 failed, 0 skipped; web 21 of 21. `AUTONOMIX_REQUIRE_DOCKER=1` turns a missing Docker into a failure instead of a skip. CI is `.github/workflows/ci.yml` (both jobs, actions pinned by commit). Baseline at `1ad066d`: backend 646, web 16.

Proof of failure first: for each fix the new tests were run against the code without the fix (by stashing `src`, or with a temporary stub) and had to fail. The counts are given per item. A test that cannot compile on the old code (it uses a new field) counts as failing, and is marked so.

## Not fixed and not part of M1 (open)

- **N-2.** A work item stays `Developing` after a crash.
- **N-3.** An Owner decision is saved before its evidence, in a separate transaction, so a crash between them leaves a decision without evidence.
- Any repair that would turn an `Unresolved` record into a verified one is excluded on purpose. Only `VerifiedMerge` unlocks work; `OwnerAttested` and `Unresolved` do not; the NEXORA Map stays read-only.
- M2 and M3 items were not started.

## ENH-008: CI and test isolation

- Commit `ce11ba6`. Adds the CI workflow and fixes test isolation: the Map's damaging test has its own host and damaging tests run first (`Support/DamagingTestsFirst.cs`); `Support/DockerFact.cs` skips Docker tests unless `AUTONOMIX_REQUIRE_DOCKER` is set, and `DockerRequirementTests` checks that switch.
- Proof: a throwaway branch `throwaway/ci-red-proof` (one broken backend test, one broken web test) made CI red as intended (backend 637 passed / 10 failed, web 15 passed / 1 failed). Its pull request #29 was closed; the branch was left for the Owner to decide.
- Limit: skipped Docker tests are skipped, not passed, when the switch is off.

## ENH-002: a BLOB is never a stored name

- Commits `d7fbaba`, `c0e169a`, `549bfba`. `Persistence/BlobGuard.cs` is an interceptor on the SQLite reader: a BLOB cell read as text through `GetString` or `GetFieldValue<string>` yields `"\u0001blob"`, decided by storage type, not column name. It covers the 14 strict-text columns, the completion method and the evidence hash. Also `CompletionRecords.IsCommitId`: a completion must name a commit id of 7 to 64 hex characters, or it is `Unresolved`.
- Tests: `BlobStorageTests.cs` (BLOB scan over the strict columns, reader paths, other columns), `NexoraVerificationApiTests.cs` (BLOB cases, commit id cases). Failed first: strict columns, evidence, completion; the commit id test failed on 7 of 11 cases.
- Limits: `GetValue` is not changed (the driver returns `byte[]`) and direct connection commands bypass the guard; the schema upgrade code reads only names and pragmas that way. Someone who can write the database can still write plain text.

## ENH-010: one instance per data folder

- Commits `e48bab9`, `a107abc`. `InstanceLock` takes an OS lock on `<DataDir>/.autonomix.lock` before the Owner token or anything else is written. A second open of the file must be refused, otherwise the folder is rejected as a file system that ignores locks. A refused start exits with code 3 and changes nothing. The message "already in use" appears only for a real lock error (macOS errno 35, Linux 11, Windows 0x20/0x21); other IO errors say the lock could not be taken.
- Tests: `InstanceLockTests.cs` with a child process (`Support/ChildHost.cs`). Failed first.
- Limits: the lock-error mapping is tested on macOS and by CI on Linux; Windows is untested. The "full disk" and "lock refused" message paths were not exercised against a real full disk. The Owner still has to delete `/Volumes/External/tmp-lockcheck`, which I left behind.

## ENH-019: schema version and upgrade steps

- Commits `d2e2ffb`, `f569b09`. `PRAGMA user_version` is read through SQLite read-only, without pooling. A database from a newer build is refused (exit 4). Upgrades are numbered steps in `Persistence/SchemaVersion.cs`. Step 1 works from the frozen `Persistence/Schema/v1.json`, never from the live model. Each step runs after a `VACUUM INTO` copy that is written under a temporary name and renamed only when whole (`autonomix.db.before-upgrade-v<from>.attempt`, one per source version, replaced on each try; it becomes `...-v<from>-<time>` when the step succeeds). A failed step exits with code 5 and changes nothing. A new database is created and stamped in one transaction.
- Fixture: `tests/Autonomix.Tests/Fixtures/legacy-1ad066d.db`, made by the real `1ad066d` build (25 tables, 15 evidence records), scanned for private strings, with neutral paths only.
- Tests: `SchemaVersionTests.cs`, `SchemaSafetyTests.cs`, `Support/SchemaProbe.cs`; 6 of 7 core tests failed first, and the five safety tests of `f569b09` failed against the old behaviour. An upgraded legacy database is compared with a new one.
- Limits: older builds have no guard and will open a newer database. Rolling back is safe only from a copy made before the upgrade (procedure in `docs/09-CONFIGURATION.md`).

## ENH-001: evidence checkpoint

- Commits `b4382bf`, `68e4e57` and the follow-up commit that carries this report. `evidence.checkpoint` in the data folder holds the id and hash of the newest record, written atomically after the commit. Schema step 2 takes the baseline (file first, then the version); a new database gets id 0; from version 2 on a missing file is `missing`, never a new baseline; a file found at version 1 is compared and not replaced. Before every append the stored record at the checkpoint id is compared (one row). A mismatch is saved in the file (expected, found, first seen), freezes the checkpoint, survives restarts, and new ids stay above everything issued. `/api/evidence/verify`, `/api/status`, the Evidence page and the Map report `ok: false` for `failed`, `missing` and `unreadable`, and verification never writes. The chain walk continues past gaps. The commands `--export-checkpoint` and `--verify-checkpoint` run read-only beside the live app; export refuses while a failure is latched.
- Follow-up after review (all tests failed first): the read-only connection is never immutable (a deterministic test of the connection string failed on the old code, 1 of 4 cases; a stress test with a second connection that opens, writes and closes passes, but did **not** reproduce the reviewer's malformed-database result on the old code in my runs, so it is a guard and not proof of the fix); any database error in the two commands is one short line and exit code 2 (2 tests failed with an unhandled `SqliteException`); stale `evidence.checkpoint.tmp-*` files are removed at startup under the lock (failed first). The restore procedure is documented.
- Tests: `EvidenceCheckpointTests.cs`, `EvidenceChainReportTests.cs`, `EvidenceCheckpointApiTests.cs`, `EvidenceCheckpointCliTests.cs`, `EvidenceCliFollowUpTests.cs`. The first round: 23 failed and 2 passed against the old code (the passers were guards, e.g. middle-of-log deletion).
- Cost: on the Mac a forced flush of the checkpoint costs about 5 ms per append (4.9 and 5.3 ms) against about 0.3 ms without; the default stays on (`Autonomix:EvidenceCheckpointFlush`).
- **Limits, stated plainly:**
  - Someone who can rewrite both the database and `evidence.checkpoint` is not detected. Only an exported copy kept elsewhere shows that.
  - A checkpoint left ahead of the database by a power loss looks like deletion; the message names both causes.
  - A database upgraded from before the feature has a baseline; deletions before it cannot be ruled out, and the check says so.
  - A latched failure has no clearing command yet (an Owner command is future work).
  - Restoring a backup needs the checkpoint moved aside (see `docs/09-CONFIGURATION.md`); records written after the copy are lost.
  - A token's first use updates its own "last used" time (existing bookkeeping, not evidence).

## Other documents changed

`docs/04-SECURITY-MODEL.md`, `07-ARCHITECTURE.md`, `08-API-REFERENCE.md`, `09-CONFIGURATION.md` and `18-NEXORA-MAP-REPORT.md` (pull request #27 is merged; findings A and B are closed on this branch only). `docs/19-ENHANCEMENT-ASSESSMENT.md` was committed on its own (`4c5686a`).

## What the auditor should check first

1. That the policy is unchanged: only `VerifiedMerge` unlocks.
2. Verification and the Map write nothing (`EvidenceCheckpointApiTests`).
3. The 1ad066d fixture through both steps, once only (`EvidenceCheckpointTests`, `SchemaVersionTests`).
4. The restore procedure on a copy of a data folder, never the real one.
