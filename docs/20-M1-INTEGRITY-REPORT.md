# M1 Integrity Foundation: report for the independent auditor

Branch `feature/m1-integrity-foundation` (worktree `Autonomix-m1`), based on `main` at `1ad066d`. Draft pull request #28, **not merged**. The branch changes behaviour at startup and in the database schema; it has **not been run against the real data folder**, only against temporary folders and one fixture.

**This report does not say M1 is verified.** It states what was done, how each part was tested, what is known to be missing, and how to reproduce every claim. Whether M1 is verified is for the auditor to decide.

## Reproduce

```
git checkout feature/m1-integrity-foundation
(cd web && npm ci && npm run build && npm test)        # Node 22 or newer; Node 20 cannot run the .ts tests
AUTONOMIX_REQUIRE_DOCKER=1 dotnet test tests/Autonomix.Tests   # Docker must be running
```

Last local run on the commit that carries N-2 and N-3 (`69f3aec`): backend 781 passed, 0 failed, 0 skipped; web 21 of 21 (Node 24; Node 22 or newer is required). `AUTONOMIX_REQUIRE_DOCKER=1` turns a missing Docker into a failure instead of a skip. CI is `.github/workflows/ci.yml` (both jobs, actions pinned by commit). Baseline at `1ad066d`: backend 646, web 16.

Proof of failure first: for each fix the new tests were run against the code without the fix (by stashing `src`, or with a temporary stub) and had to fail. The counts are given per item. A test that cannot compile on the old code (it uses a new field) counts as failing, and is marked so.

## Not fixed and not part of M1 (open)

- N-2 and N-3 are done on this branch (see their sections below). What remains open of them is listed there: the places that still save state and evidence separately, orphans left by a failed work item creation, and containers left by a kill.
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

## N-2: a work item no longer stays stuck after a crash

- Commit `7d8cf36`. `WorkItemService.RecoverAfterRestartAsync` (`WorkItemService.Recovery.cs`) is called from `ApiApp.InitialiseAsync`: under the instance lock (taken in `Build`), after the schema upgrade and before any hosted service, so before the task engine starts. A work item that is `Developing`, `Verifying` or `Reviewing` and has no run behind it is set to `Failed` with a note ("The platform stopped during ...; nothing was resumed ..."), and a `work_item_recovered_after_restart` record (Observed) is saved with it in one transaction (`SaveWithEvidenceAsync`). The Owner can then run the developer again, re-run verification, request a review (the verification result is kept) or reject.
- What counts is the task row, not `Interrupted`: `Queued` is left alone (the engine puts it back in the queue); `Running`, `WaitingApproval`, any finished status (the pipeline listener never ran) and a missing row or no recorded task id are stuck. `Verifying` is always stuck, because verification runs inside the process. Never changed: an `Unrecognized` status (not selected, and `Change` would not write over it), a completed item, and the Owner's decision fields (never written). A second run selects nothing and adds no record. Nothing is resumed and no task is created. The Map reads `Failed`, so the node is not running (tested through `MapService`).
- Tests: `WorkItemRecoveryTests.cs` (20: each case of the order, atomicity with an evidence trigger, idempotence, nothing resumed, the never-change cases, the Map) and `WorkItemRecoveryProcessTests.cs` (a real child process, its "model" a socket that never answers, killed with SIGKILL during the developer run, restarted twice: `Failed` once, one record, unchanged the second time). Proof of failure first: against a stub 17 of the 20 failed (the other three are guards: queued, never-change, nothing resumed); the process test failed with the startup call removed and passed three times in a row with it. Full suite after the item: backend 765 passed.
- **Check and report: does a kill leave a test container running? Yes.** I started a child API with a profile that sleeps 100 s, called verify, and killed the child with SIGKILL while the container ran: `docker ps` still listed `ax-<run id>` three seconds later. The container is started with `docker run --rm --name ax-<id>` and removed by the platform's own cleanup (`KillContainerAsync`, in `finally` and on cancel/timeout), which cannot run after a SIGKILL; the in-container command, not the profile's timeout, then decides how long it lives, and nothing at startup looks for old `ax-` containers. I removed my container by its exact name. Not fixed (not in scope). A developer run kills no container, because the agent runtime starts none. After such a kill, recovery sets the item to `Failed` ("during verification"), which is correct, but the container is not touched.
- Limits: recovery decides at startup only; a work item that is stuck in a live process (a lost pipeline callback without a restart) is not covered. If recovery itself throws (for example the log cannot be written), the failure is logged and the platform starts; the items are checked again at the next start. `TaskEngine.RecoverAsync` (tasks) still runs later and is unchanged.

## N-3: a decision and its evidence are saved together

- Commit `69f3aec`. In scope and now one transaction with their record: Owner accept and reject, work item creation, project creation, the verification result (kind `Verified` or `Observed` as before), a submitted review (`Claimed`), ready for the Owner / needs work, the audit result (`WorkItemService.SaveAuditAsync` now takes the record), and approval approve and reject. No record changes its content or type name.
- **Trap 1.** `SaveWithEvidenceAsync` throws `InvalidOperationException` when the context has an open transaction (`Database.CurrentTransaction`); it is not wrapped in one anywhere. Tested (nothing stored, checkpoint unmoved). An ambient `TransactionScope` is not tested: the SQLite provider already refuses to run under one (its own `AmbientTransactionWarning` error).
- **Trap 2.** `ApprovalService.DecideAsync` no longer uses `ExecuteUpdate`. It loads the pending, unexpired approval and saves it with its record; `Approval.Status` is a `[ConcurrencyCheck]`, so a request that lost a race (another decision, or an expiry) gets `DbUpdateConcurrencyException` and returns false. This changes no table or column. Tested: 12 concurrent decisions store exactly one; an expired approval cannot be decided; both repeated 5 times.
- **Trap 3.** The waiting agent is released and the live event published after the save. Tested with an event recorder: after a failed save the request task is still waiting, the approval is `Pending`, no `approval` event was sent.
- **Trap 4.** Creation saves the row and its record together, so a failed save leaves no work item row. The git worktree, its branch and the two workspace registrations (each saved with its own record by `WorkspaceService`) are made earlier and cannot be undone by a transaction. They are **left in place**, not deleted, and the failure logs their paths and ids. They carry the new id of this call; they are orphans (a worktree folder and branch, two `Workspace` rows and their `workspace_created` records). The next attempt makes new ones.
- Tests: `AtomicDecisionTests.cs` (16). For each operation an evidence-insert trigger fails the save: nothing stored, checkpoint unmoved (or, for verification, not ahead of the log), the same call succeeds after the trigger is dropped, and for approvals the agent is not released. Verification and audit are also tested the other way round (the result cannot be saved: no record may remain). Proof of failure first: 13 of the 17 first written failed on the old code. The 4 that passed are guards: verification and audit already wrote the record before the state, so a failing record already stored nothing (their real defect was the other direction, which the added tests catch), approvals already decided once, and expiry. Full suite after the item: backend 781 passed.
- **Other places that still save state and evidence separately (report only, not changed).** From a scan of every `AppendAsync` call for a save just before or after it (a heuristic: read each before relying on it). State saved first, record after (a crash between leaves a change with no record): `TeamService` create/update/delete; `AgentService` create/update; `ScheduleService` create/update/delete/run; `McpService` create, approve, delete, update tool, start; `McpGatewayService` publish, update, delete; `DocReviewService` create, answer, delete, fail, review; `WikiService` write, delete; `AccessTokens` insert and revoke; `WorkspaceService` create sandbox and register worktree; `TaskService` create and cancel; `TaskEngine` start (`ProcessAsync`), finish (`FinishAsync`) and `RecoverAsync`; `ApprovalService.RequestAsync` (approval row, then `approval_requested`); the task-graph confirm path calls `UpdateRecordedAsync` and is atomic. Records written with no state beside them (not a split save): `ToolExecutor`, `ProviderRouter`, `ContainerRunner.RunAsync`, `AgentRuntime`, the gateway's refusals and runs, `verification_unavailable` and `graph.start_refused`. `ApprovalService` also still saves `approval_expired` and `approval_abandoned` separately from the status update, and `TaskEngine.RecoverAsync` expires approvals with no record at all.
- Limits: the old order of verification and audit (record, then state) is gone; both are now one save, but the container run and the audit's model call happen before it and are not undone. A failed verification save leaves the work item `Verifying` with no result until the Owner runs it again or the next restart marks it `Failed` (N-2). Nothing here changes who can decide: only the Owner API decides an approval.

## Other documents changed

`docs/04-SECURITY-MODEL.md`, `07-ARCHITECTURE.md`, `08-API-REFERENCE.md`, `09-CONFIGURATION.md` and `18-NEXORA-MAP-REPORT.md` (pull request #27 is merged; findings A and B are closed on this branch only). `docs/19-ENHANCEMENT-ASSESSMENT.md` was committed on its own (`4c5686a`).

## What the auditor should check first

1. That the policy is unchanged: only `VerifiedMerge` unlocks.
2. Verification and the Map write nothing (`EvidenceCheckpointApiTests`).
3. The 1ad066d fixture through both steps, once only (`EvidenceCheckpointTests`, `SchemaVersionTests`).
4. The restore procedure on a copy of a data folder, never the real one.
