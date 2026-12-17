# M1 Integrity Foundation: report for the independent auditor

Branch `feature/m1-integrity-foundation` (worktree `Autonomix-m1`), based on `main` at `1ad066d`. Draft pull request #28, **not merged**. The branch changes behaviour at startup and in the database schema; it has **not been run against the real data folder**, only against temporary folders and one fixture.

**This report does not say M1 is verified.** It states what was done, how each part was tested, what is known to be missing, and how to reproduce every claim. Whether M1 is verified is for the auditor to decide.

## Reproduce

```
git checkout feature/m1-integrity-foundation
(cd web && npm ci && npm run build && npm test)        # Node 22 or newer; Node 20 cannot run the .ts tests
AUTONOMIX_REQUIRE_DOCKER=1 dotnet test tests/Autonomix.Tests   # Docker must be running
```

Last local run after work order 4, items 1 to 4 (`aa18422`): backend 960 passed, 0 failed, 0 skipped; web 21 of 21 (Node 24; Node 22 or newer is required; no web file changed after that web run). The count includes the N-2 follow-up below. `AUTONOMIX_REQUIRE_DOCKER=1` turns a missing Docker into a failure instead of a skip. CI is `.github/workflows/ci.yml` (both jobs, actions pinned by commit). Baseline at `1ad066d`: backend 646, web 16.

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
- Limits: the lock-error mapping is tested on macOS and by CI on Linux; Windows is untested. The "full disk" and "lock refused" message paths were not exercised against a real full disk.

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
- **Follow-up after the audit (one item must not stop the rest).** Found by the auditor: a stuck work item whose row cannot be read (`UpdatedAt = 'garbage'`) made `RecoverAfterRestartAsync` throw, so a healthy stuck item behind it stayed `Developing` after every restart. Now each item is handled on its own (`RecoverOneAsync`): one that cannot be read or saved is logged at error level by id and skipped, the damaged row is never written to, and the others are recovered. A cancellation still stops the run. Because a failed save is now skipped too, the evidence-failure test no longer expects an exception: it expects 0 moved, the item unchanged, and the item recovered once the cause is gone. Test `An_item_that_cannot_be_read_is_logged_and_skipped_and_the_ones_behind_it_are_still_recovered` (damaged item oldest, two healthy stuck items behind it, raw columns of the damaged row compared before and after, log line names only the damaged id) failed first on the old code with the reported `FormatException`; the changed atomicity test failed first too. Backend 782 passed. Limit: a skipped item stays stuck until it is repaired by hand; it is retried at every start.
- Limits: recovery decides at startup only; a work item that is stuck in a live process (a lost pipeline callback without a restart) is not covered. If the list of stuck items cannot be read at all, or recovery throws for another reason, the failure is logged and the platform starts; the items are checked again at the next start. `TaskEngine.RecoverAsync` (tasks) still runs later and is unchanged.

## N-3: a decision and its evidence are saved together

- Commit `69f3aec`. In scope and now one transaction with their record: Owner accept and reject, work item creation, project creation, the verification result (kind `Verified` or `Observed` as before), a submitted review (`Claimed`), ready for the Owner / needs work, the audit result (`WorkItemService.SaveAuditAsync` now takes the record), and approval approve and reject. No record changes its content or type name.
- **Trap 1.** `SaveWithEvidenceAsync` throws `InvalidOperationException` when the context has an open transaction (`Database.CurrentTransaction`); it is not wrapped in one anywhere. Tested (nothing stored, checkpoint unmoved). An ambient `TransactionScope` is not tested: the SQLite provider already refuses to run under one (its own `AmbientTransactionWarning` error).
- **Trap 2.** `ApprovalService.DecideAsync` no longer uses `ExecuteUpdate`. It loads the pending, unexpired approval and saves it with its record; `Approval.Status` is a `[ConcurrencyCheck]`, so a request that lost a race (another decision, or an expiry) gets `DbUpdateConcurrencyException` and returns false. This changes no table or column. Tested: 12 concurrent decisions store exactly one; an expired approval cannot be decided; both repeated 5 times.
- **Trap 3.** The waiting agent is released and the live event published after the save. Tested with an event recorder: after a failed save the request task is still waiting, the approval is `Pending`, no `approval` event was sent.
- **Trap 4.** Creation saves the row and its record together, so a failed save leaves no work item row. The git worktree, its branch and the two workspace registrations (each saved with its own record by `WorkspaceService`) are made earlier and cannot be undone by a transaction. They are **left in place**, not deleted, and the failure logs their paths and ids. They carry the new id of this call; they are orphans (a worktree folder and branch, two `Workspace` rows and their `workspace_created` records). The next attempt makes new ones.
- Tests: `AtomicDecisionTests.cs` (16). For each operation an evidence-insert trigger fails the save: nothing stored, checkpoint unmoved (or, for verification, not ahead of the log), the same call succeeds after the trigger is dropped, and for approvals the agent is not released. Verification and audit are also tested the other way round (the result cannot be saved: no record may remain). Proof of failure first: 13 of the 17 first written failed on the old code. The 4 that passed are guards: verification and audit already wrote the record before the state, so a failing record already stored nothing (their real defect was the other direction, which the added tests catch), approvals already decided once, and expiry. Full suite after the item: backend 781 passed.
- **Other places that still save state and evidence separately (report only, not changed).** From a scan of every `AppendAsync` call for a save just before or after it (a heuristic: read each before relying on it). State saved first, record after (a crash between leaves a change with no record): `TeamService` create/update/delete; `AgentService` create/update; `ScheduleService` create/update/delete/run; `McpService` create, approve, delete, update tool, start; `McpGatewayService` publish, update, delete; `DocReviewService` create, answer, delete, fail, review; `WikiService` write, delete; `AccessTokens` insert and revoke; `WorkspaceService` create sandbox and register worktree; `TaskService` create and cancel; `TaskEngine` start (`ProcessAsync`), finish (`FinishAsync`) and `RecoverAsync`; `ApprovalService.RequestAsync` (approval row, then `approval_requested`); the task-graph confirm path calls `UpdateRecordedAsync` and is atomic. Records written with no state beside them (not a split save): `ToolExecutor`, `ProviderRouter`, `ContainerRunner.RunAsync`, `AgentRuntime`, the gateway's refusals and runs, `verification_unavailable` and `graph.start_refused`. `ApprovalService` also still saves `approval_expired` and `approval_abandoned` separately from the status update, and `TaskEngine.RecoverAsync` expires approvals with no record at all.
- Limits: the old order of verification and audit (record, then state) is gone; both are now one save, but the container run and the audit's model call happen before it and are not undone. A failed verification save leaves the work item `Verifying` with no result until the Owner runs it again or the next restart marks it `Failed` (N-2). Nothing here changes who can decide: only the Owner API decides an approval.

## Fix 1: a BLOB is never a typed value (audit P1-3)

- `BlobGuardReader` (`Persistence/BlobGuard.cs`): besides text, every typed read of a cell of storage class BLOB (boolean, byte, char, date, decimal, double, float, GUID, 16/32/64-bit integer, and `GetFieldValue<T>` for any T other than string, bytes or object) throws `InvalidCastException`. `TaskGraphStore` already reads a failing row on its own and reports it, so a completion whose `CompletedAt` is a BLOB is neither Verified nor unlock-eligible and its dependent is not available, while the rest of the project stays readable. Direct reads: `CheckpointBaseline.Head` refuses a BLOB id or hash (the upgrade step fails and changes nothing); `HashAt` reads `as string`, so a BLOB is "no such record", which latches a failure.
- One bad row must not stop startup: the seeding of the default agents asks only whether the name exists (`AgentService.SeedDefaultsAsync`), kickoff interruption marking handles each review and step alone (`DocReviewService.MarkInterruptedAsync`, logged by the runner), and work item recovery already handles each item alone.

### Inventory of the columns that decide something

Generated by `BlobInventoryTests` from the EF model: every column of every entity (261 at the time of writing) is probed with a real `CAST(... AS BLOB)` through the real read path, and the test fails if a BLOB ever yields a usable value, if a column of a deciding table has no role, or if this table is out of date. To regenerate: `AUTONOMIX_WRITE_INVENTORY=1 dotnet test tests/Autonomix.Tests --filter BlobInventoryTests`.

<!-- inventory:start (generated by BlobInventoryTests) -->
| Entity (table) | Column | Type | Stored as | Decides | Read path | A BLOB gives |
|---|---|---|---|---|---|---|
| AccessToken | CreatedAt | DateTime | TEXT | token | EF | row unreadable (`InvalidCastException`) |
| AccessToken | ExpiresAt | DateTime | TEXT | token | EF | row unreadable (`InvalidCastException`) |
| AccessToken | Hash | String | TEXT | token | EF | text `\u0001blob` (matches no stored name) |
| AccessToken | LastUsedAt | DateTime? | TEXT | token | EF | row unreadable (`InvalidCastException`) |
| AccessToken | RevokedAt | DateTime? | TEXT | token | EF | row unreadable (`InvalidCastException`) |
| AccessToken | ScopesJson | String | TEXT | token, permission | EF string, then `JsonSerializer` in `AccessToken.GetScopes`: the marker text is not JSON, so the read throws and the token authorises nothing | text `\u0001blob` (matches no stored name) |
| Agents | CreatedAt | DateTime | TEXT | permission | EF | row unreadable (`InvalidCastException`) |
| Agents | GrantsJson | String | TEXT | permission | EF string, then `JsonSerializer` in `AgentProfile.GetGrants`: the marker text is not JSON, so the read throws and no tool is granted | text `\u0001blob` (matches no stored name) |
| Agents | Role | AgentRole | TEXT | permission | EF | fallback `Unrecognized` |
| Approvals | ArgsHash | String | TEXT | approval | EF | text `\u0001blob` (matches no stored name) |
| Approvals | ArgsJson | String | TEXT | approval | EF | text `\u0001blob` (matches no stored name) |
| Approvals | CreatedAt | DateTime | TEXT | approval | EF | row unreadable (`InvalidCastException`) |
| Approvals | DecidedAt | DateTime? | TEXT | approval | EF | row unreadable (`InvalidCastException`) |
| Approvals | DecidedBy | String | TEXT | approval | EF | text `\u0001blob` (matches no stored name) |
| Approvals | ExpiresAt | DateTime | TEXT | approval | EF | row unreadable (`InvalidCastException`) |
| Approvals | Status | ApprovalStatus | TEXT | approval | EF | fallback `Unrecognized` |
| Approvals | TaskId | String | TEXT | approval | EF | text `\u0001blob` (matches no stored name) |
| Blocker | Category | BlockerCategory | TEXT | status | EF | fallback `Unrecognized` |
| Blocker | CreatedAt | DateTime | TEXT | status | EF | row unreadable (`InvalidCastException`) |
| Blocker | NodeId | String | TEXT | dependency | EF | text `\u0001blob` (matches no stored name) |
| Blocker | ProjectId | String | TEXT | dependency | EF | text `\u0001blob` (matches no stored name) |
| Blocker | ResolvedAt | DateTime? | TEXT | status | EF | row unreadable (`InvalidCastException`) |
| Blocker | Severity | BlockerSeverity | TEXT | status | EF | fallback `Unrecognized` |
| Blocker | Status | BlockerStatus | TEXT | status | EF | fallback `Open` |
| DevelopmentNode | CreatedAt | DateTime | TEXT | dependency | EF | row unreadable (`InvalidCastException`) |
| DevelopmentNode | Deferred | Boolean | INTEGER | status | EF | row unreadable (`InvalidCastException`) |
| DevelopmentNode | NodeType | NodeType | TEXT | dependency | EF | fallback `Unrecognized` |
| DevelopmentNode | ParentNodeId | String | TEXT | dependency | EF | text `\u0001blob` (matches no stored name) |
| DevelopmentNode | ProjectId | String | TEXT | dependency | EF | text `\u0001blob` (matches no stored name) |
| DevelopmentNode | UpdatedAt | DateTime | TEXT | dependency | EF | row unreadable (`InvalidCastException`) |
| Evidence | At | DateTime | TEXT | status | EF | row unreadable (`InvalidCastException`) |
| Evidence | DataJson | String | TEXT | status | EF | text `\u0001blob` (matches no stored name) |
| Evidence | Hash | String | TEXT | status | EF | text `\u0001blob` (matches no stored name) |
| Evidence | Kind | EvidenceKind | TEXT | status | EF | fallback `Unrecognized` |
| Evidence | PrevHash | String | TEXT | status | EF | text `\u0001blob` (matches no stored name) |
| Evidence | TaskId | String | TEXT | status | EF | text `\u0001blob` (matches no stored name) |
| McpServer | ApprovedAt | DateTime? | TEXT | permission | EF | row unreadable (`InvalidCastException`) |
| McpServer | CommandJson | String | TEXT | permission | EF | text `\u0001blob` (matches no stored name) |
| McpServer | CreatedAt | DateTime | TEXT | permission | EF | row unreadable (`InvalidCastException`) |
| McpServer | EnvJson | String | TEXT | permission | EF | text `\u0001blob` (matches no stored name) |
| McpServer | ImageId | String | TEXT | permission | EF | text `\u0001blob` (matches no stored name) |
| McpServer | ManifestSha | String | TEXT | permission | EF | text `\u0001blob` (matches no stored name) |
| McpServer | Status | McpServerStatus | TEXT | permission | EF | fallback `Disabled` |
| McpServer | Transport | McpTransport | TEXT | permission | EF | row unreadable (`InvalidOperationException`) |
| McpToolPin | AutoAllow | Boolean | INTEGER | permission | EF | row unreadable (`InvalidCastException`) |
| McpToolPin | Risk | McpRisk | TEXT | permission | EF | fallback `External` |
| McpToolPin | SchemaJson | String | TEXT | permission | EF | text `\u0001blob` (matches no stored name) |
| McpToolPin | ServerId | String | TEXT | permission | EF | text `\u0001blob` (matches no stored name) |
| NodeDependency | CreatedAt | DateTime | TEXT | dependency | EF | row unreadable (`InvalidCastException`) |
| NodeDependency | DependencyType | DependencyType | TEXT | dependency | EF | fallback `Unrecognized` |
| NodeDependency | PredecessorNodeId | String | TEXT | dependency | EF | text `\u0001blob` (matches no stored name) |
| NodeDependency | ProjectId | String | TEXT | dependency | EF | text `\u0001blob` (matches no stored name) |
| NodeDependency | SuccessorNodeId | String | TEXT | dependency | EF | text `\u0001blob` (matches no stored name) |
| PublishedAgent | AgentId | String | TEXT | permission | EF | text `\u0001blob` (matches no stored name) |
| PublishedAgent | CreatedAt | DateTime | TEXT | permission | EF | row unreadable (`InvalidCastException`) |
| PublishedAgent | Enabled | Boolean | INTEGER | permission | EF | row unreadable (`InvalidCastException`) |
| PublishedAgent | UpdatedAt | DateTime | TEXT | permission | EF | row unreadable (`InvalidCastException`) |
| Tasks | AgentId | String | TEXT | permission | EF | text `\u0001blob` (matches no stored name) |
| Tasks | CreatedAt | DateTime | TEXT | status | EF | row unreadable (`InvalidCastException`) |
| Tasks | FinishedAt | DateTime? | TEXT | status | EF | row unreadable (`InvalidCastException`) |
| Tasks | Kind | TaskKind | TEXT | permission | EF | fallback `Chat` |
| Tasks | SessionId | String | TEXT | status | EF | text `\u0001blob` (matches no stored name) |
| Tasks | StartedAt | DateTime? | TEXT | status | EF | row unreadable (`InvalidCastException`) |
| Tasks | Status | AgentTaskStatus | TEXT | status | EF | row unreadable (`InvalidOperationException`) |
| Tasks | WorkItemId | String | TEXT | status | EF | text `\u0001blob` (matches no stored name) |
| Tasks | WorkspaceId | String | TEXT | permission | EF | text `\u0001blob` (matches no stored name) |
| Tasks | WriteRootsJson | String | TEXT | permission | EF string, then `GetWriteRoots`: not JSON, so no folder is writable | text `\u0001blob` (matches no stored name) |
| WorkItem | AcceptedDiffSha | String | TEXT | approval | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | AuditedDiffSha | String | TEXT | approval | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | AuditJson | String | TEXT | approval | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | AuditPassed | Boolean? | INTEGER | approval | EF | row unreadable (`InvalidCastException`) |
| WorkItem | CompletedAt | DateTime? | TEXT | completion | EF | row unreadable (`InvalidCastException`) |
| WorkItem | CompletedCommit | String | TEXT | completion | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | CompletionMethod | String | TEXT | completion | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | CreatedAt | DateTime | TEXT | status | EF | row unreadable (`InvalidCastException`) |
| WorkItem | DeveloperAgentId | String | TEXT | permission | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | DeveloperTaskId | String | TEXT | status | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | DeveloperWorkspaceId | String | TEXT | permission | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | NodeId | String | TEXT | completion, dependency | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | OwnerDecision | String | TEXT | approval | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | ProjectId | String | TEXT | dependency | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | ReviewedDiffSha | String | TEXT | status | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | ReviewerAgentId | String | TEXT | permission | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | ReviewerChainJson | String | TEXT | permission | EF string, then `WorkItem.GetReviewerChain`: not JSON, so the chain cannot be resolved | text `\u0001blob` (matches no stored name) |
| WorkItem | ReviewerTaskId | String | TEXT | status | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | ReviewerWorkspaceId | String | TEXT | permission | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | ReviewsJson | String | TEXT | status | EF string, then `WorkItem.GetReviews`: not JSON, so the item cannot become ready | text `\u0001blob` (matches no stored name) |
| WorkItem | ReviewVerdict | String | TEXT | status | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | Status | WorkItemStatus | TEXT | status | EF | fallback `Unrecognized` |
| WorkItem | TeamId | String | TEXT | permission | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | UpdatedAt | DateTime | TEXT | status | EF | row unreadable (`InvalidCastException`) |
| WorkItem | VerificationJson | String | TEXT | status | EF string, then `JsonSerializer` in the review start: not JSON, so the review is refused | text `\u0001blob` (matches no stored name) |
| WorkItem | VerificationPassed | Boolean? | INTEGER | status | EF | row unreadable (`InvalidCastException`) |
| WorkItem | VerifiedDiffSha | String | TEXT | status | EF | text `\u0001blob` (matches no stored name) |
| WorkItem | WriteRootsJson | String | TEXT | permission | EF string, then `GetWriteRoots`: not JSON, so no folder is writable | text `\u0001blob` (matches no stored name) |
<!-- inventory:end -->

Reads that do not go through an entity (checked by `Every_direct_database_read_is_in_the_documented_list`, which fails when another source file reads the database by hand):

| File | Reads | A BLOB gives |
|---|---|---|
| `Autonomix.Platform/Evidence/CheckpointBaseline.cs` | `Head` (newest `Evidence.Id`, `Hash`), `HashAt` (`Evidence.Hash` by id), `Count` | `Head`: `InvalidCastException`, the step fails and changes nothing. `HashAt`: null, read as "no such record", which latches a failure. `Count`: no column data |
| `Autonomix.Platform/Evidence/EvidenceService.cs` | `PRAGMA user_version` through `SqlQuery<long>` | no table data |
| `Autonomix.Platform/Persistence/SchemaVersion.cs` | `PRAGMA user_version`, table and index names, `PRAGMA table_info` | no row data; names only |

## Other documents changed

`docs/04-SECURITY-MODEL.md`, `07-ARCHITECTURE.md`, `08-API-REFERENCE.md`, `09-CONFIGURATION.md` and `18-NEXORA-MAP-REPORT.md` (pull request #27 is merged; findings A and B are closed on this branch only). `docs/19-ENHANCEMENT-ASSESSMENT.md` was committed on its own (`4c5686a`).

## What the auditor should check first

1. That the policy is unchanged: only `VerifiedMerge` unlocks.
2. Verification and the Map write nothing (`EvidenceCheckpointApiTests`).
3. The 1ad066d fixture through both steps, once only (`EvidenceCheckpointTests`, `SchemaVersionTests`).
4. The restore procedure on a copy of a data folder, never the real one.


**Fix 1 limit.** Recovery selects stuck items with the SQL filter `CompletedAt == null`; an item whose `CompletedAt` is a BLOB is therefore not selected and is not recovered (it stays unverified and unlocks nothing; the Map still answers). Proof of failure: typed reads and the startup test failed on the old code; `BlobBaselineTests.Head_with_a_text_hash_takes_the_baseline_and_with_a_blob_hash_refuses` fails when `CheckpointBaseline.cs` is reverted (re-run: 1 failed, 1 passed). Token, JSON and `HashAt` pins are guards (they passed on old code). Command: `AUTONOMIX_REQUIRE_DOCKER=1 dotnet test tests/Autonomix.Tests` gives 813 passed.

## Work order 3, Fix 2: the approval lifecycle

Source methods (all in `ApprovalService` unless noted): `RequestAsync` (approval row, task to `WaitingApproval` and `approval_requested` in one save; on failure nothing is stored and the waiter is removed), `ConsumeAsync` (state change and a new record `approval_consumed` in one save; single use, hash, task and expiry checks kept; a failed save returns false, so `ToolExecutor` denies and the tool does not run), `MarkExpiredAsync` (expiry or abandonment with `approval_expired` / `approval_abandoned`; if a decision won the race the stored decision is reported), `ExpireOpenAfterRestartAsync` (new, one save per approval, new record type `approval_expired_by_restart`, a failing row is logged by id and skipped) and `TaskEngine.RecoverAsync` (one save per interrupted task with `task_interrupted_by_restart`, a failing task is logged by id and skipped). `SaveWithEvidenceAsync` is not wrapped in a transaction. Existing record types and contents are unchanged; `approval_consumed` and `approval_expired_by_restart` are new.

Tests (`ApprovalLifecycleTests`, 10). Run on the old `ApprovalService` and `TaskEngine`: 7 failed (request, consume with a failing record, the consume hash/task/once check, expiry without record, abandonment, startup approvals, startup tasks), 2 passed and are guards (an expiry and its record together; a decision at the same moment as an expiry, 20 trials with the decision fired from 40 ms before to 30 ms after the expiry, each ending in one final state with one matching record and a matching result). Full backend suite after Fix 2: 822 passed.

A race found afterwards, by CI: the CI run on the Fix 3 commit failed once in the 20-trial decision/expiry test (`A_decision_and_an_expiry_at_the_same_moment...`). Cause, in `RequestAsync`: when the expiry fired right after the Owner's decision was stored, the waiter had not been released yet (`DecideAsync` releases it after its save and its live event), so the agent was told the approval expired although the stored state was `Approved`. Fix: after a failed expiry the stored status is read (`MarkExpiredAsync` now returns the final status) and a stored decision is reported as that decision. Test `A_decision_that_is_stored_just_before_the_expiry_is_reported_to_the_agent_as_that_decision` holds the decision's event back for 400 ms with a 250 ms expiry; it failed on the old fallback and passes now. The 20-trial test stays as a guard. Full suite after this: 852 passed.

Remaining window: a record that fails at expiry leaves the row `Pending` past its `ExpiresAt`. It cannot be decided (`DecideAsync` checks the expiry) and it expires at the next start; until then the list shows it as pending.

## Work order 3, Fix 3: the lock survives deleting its file

Source: `FolderLock` (new, `src/Autonomix.Api/FolderLock.cs`) and `InstanceLock.Acquire`. After the file lock, an exclusive `flock` (`LOCK_EX|LOCK_NB`) is taken on the data folder itself through libc (`open` with `O_CLOEXEC`, then `flock`). The descriptor is close-on-exec, so git and docker do not inherit it. The same self-check as the file lock: a second `flock` on the folder is attempted while the first is held, and if it succeeds the start is refused ("does not enforce folder locks"). A folder that is held gives the same message and exit code 3 as before; any other failure refuses the start with a message (no weaker lock). Windows has no folder lock (`FolderLock.Supported` is false there); on Windows only the file lock applies.

Confirmed on macOS on an external APFS volume (local, journaled): the repository lives there. A test creates its folder on the volume it runs from when that is an external volume (it returns early elsewhere), holds the lock, deletes the lock file and is refused. A second instance in a real child process, with the first one's lock file deleted, exits with code 3 and the first one's running task stays `Running` (`FolderLockTests`, 10 tests). The Linux path is covered by CI (the test project runs on Ubuntu there).

Proof of failure: with `FolderLock.Supported` forced to false (the old behaviour) 6 of the 9 in-process tests fail (deleted lock file, replaced lock file, symlink, `..` path, hard link, the self-check) and the child-process test fails too (the second instance starts). With `O_CLOEXEC` removed the close-on-exec test fails. Guards, which pass on the old code: the same-folder refusal in general, the hard link to the lock file in another folder (the file lock is the same inode), and the inheritance test (a started `sleep` does not keep the lock after dispose). The inheritance test cannot fail on macOS: the runtime starts processes with `posix_spawn` and closes inherited descriptors there; with `O_CLOEXEC` removed it still passed. On Linux a missing flag would be inherited, and the flag test checks it directly.

Assumptions and limits: this protects one machine and one local folder, not a network file system (the self-check refuses one that ignores the lock). Moving or renaming the data folder while it runs keeps the lock (the lock is on the folder object). Replacing the whole folder with another one is not detected. A process that is not Autonomix and takes a `flock` on the folder keeps Autonomix from starting; that is the intended result.

## Work order 3, proof 4: fault injection around the checkpoint

Seam: `EvidenceCheckpointStore.Fault` (null in production; a per-host property, not a static) is called at `before-commit` and `after-commit` (`EvidenceService.SaveWithEvidenceAsync`) and at `temp-half` (half of the bytes are in the temporary file), `before-rename` and `after-rename` (`CheckpointFile.Write`). A throw there simulates the failure.

Tests (`CheckpointFaultTests`, 18 cases): an I/O error at each of the 5 points; a process death at each of the 5 (the exception stops the save where a kill would, the files are left as a kill leaves them, including a half and a whole temporary file, and the app is started again on them); a cancellation at each of the 5, and a token cancelled before the call; and a mismatch whose latch cannot be written. After every case the invariant is computed without the service's own comparison: the checkpoint's id is stored in the database with the same hash, or the reported status is not `ok`. All 18 pass. Result per point: before the commit nothing is stored and the checkpoint is unmoved; after the commit the record is stored and the checkpoint is behind the log (allowed; the next write catches up, also after a restart); a failure while writing or renaming leaves the old checkpoint, no temporary file, status `writeFailed`; after the rename the new checkpoint is in place. A restart removes stale temporary files (under the instance lock) and ends with status `ok` after the next save. A cancellation either stops before the commit or comes after it, where nothing uses the token any more, so the record and its checkpoint are both stored.

One fix, found by writing the test: `EvidenceCheckpointStore.Write` caught only I/O errors, so any other failure of the write (it runs after the commit) escaped, and the caller was told the save failed although the record was stored. It now catches every failure of the write and reports it as `writeFailed`. Test `A_failure_of_any_kind_while_writing_the_checkpoint_does_not_fail_the_save` failed on the old code and passes now; the other 17 cases are guards (they pass on the old code).

Mismatch whose latch cannot be written (`A_mismatch_whose_latch_cannot_be_written...`): the checkpoint's own record is rewritten, every checkpoint write is made to fail, a record is appended. The mismatch is reported (`failed`, found by the comparison on every check), the checkpoint file is unchanged (not latched, not moved), the record is stored. After the fault is removed the next save writes the latch with the checkpoint still at its last good id and hash, and ids stay above everything issued; a restart still reports `failed`.

Remaining window, stated plainly: (1) A power loss or crash after the commit and before the checkpoint write leaves the checkpoint behind the log. This is allowed and is not tampering; records between the checkpoint and the end are protected by the hash chain only, not by the checkpoint, until the next write. (2) If a latch cannot be written, the failure is reported from the comparison on every check and every save, but it exists only in memory and in the log/checkpoint difference until a latch write succeeds; if the process dies in that time and the checkpoint file is also unwritable, the next start finds the same mismatch and latches it then. (3) An attacker who can write the data folder can rewrite both the database and the checkpoint together; the exported checkpoint (kept elsewhere) is the answer to that, and it is not automatic. (4) A disk that reorders writes can make a correct log look mismatched after a power loss; the message says so.

## Work order 3, proof 5: privacy

The sentence that named a leftover test folder on the local volume is removed from this document. `scripts/privacy_scan.py` reads every tracked file as bytes (`git ls-files -z`) and every text and BLOB column of every committed SQLite database through SQLite, and looks for home and volume paths, session scratch paths, e-mail addresses, private keys, and GitHub, OpenAI-style, AWS, Slack and Autonomix (`amx_pat_`) tokens. `scripts/privacy_allowlist.json` lists what is allowed, each entry with a file pattern, a kind, a text pattern and a reason; an entry that matches nothing fails the run, so the list cannot go stale, and a secret is never printed in full. `--self-test` proves the scanner finds each of the 12 kinds in plain bytes, and a text and a BLOB column through SQLite. CI runs both in a new `privacy` job. The scanner and its allow list are the only files not scanned (they hold the patterns). The first CI run of this job failed because they were scanned; fixed. Result at this commit: 280 tracked files scanned, 1 database (the legacy fixture), 261 columns read through SQLite, nothing found that is not on the list, and the fixture has no finding at all.

Allowed, with reasons in the file: fake secrets that tests write to prove the redactor removes them (sk- keys, AKIA keys, one private key header with a short fake body); placeholder addresses on `.invalid`; the container user's home folder in `compose.yaml`; and the older documents below.

Older documents that name local paths, other projects or the Keychain, for the Owner to decide (not changed):
- `docs/01-AUDIT.md` (lines 16, 19, 22): the local volume and the path of another project (the LIMS repository), its worktrees and branches; names of LADCP folders.
- `docs/02-OWNER-DECISION-PACKAGE.md` (65, 115, 130): the local volume; a proposal to use the other project as a test target.
- `docs/03-WP0-SPIKE-AND-DECISIONS.md` (13): the path of an encrypted backup image on the local volume.
- `docs/04-SECURITY-MODEL.md` (167): says the key store could use the macOS Keychain; no item name, but it names the mechanism.
- `docs/05-DEFINITION-OF-DONE-REPORT.md` (27) and `docs/18-NEXORA-MAP-REPORT.md` (11, 91): the local volume and the names of worktree folders.
- `docs/evidence-nexora-dim-01/scripts/*` (`common.py`, `perf.py`, `ui_server.py`, `ui_server2.py`, `tail.py`, `upgrade.py`, `cdp.mjs`): paths on the local volume and in the session scratch folder.
Also: README.md names the public repository owner in the clone URL (public by design).

## Work order 4, item 1: permission changes are stored with their record

Reproduced at `37ab089` through the API with evidence writes failing: token creation, token revocation and an agent update (removing `write_file` from the tools that need approval) each answered 500 and the change stayed stored.

Changed to `SaveWithEvidenceAsync` (record types and contents kept): `AccessTokenService.CreateAsync` and `RevokeAsync`; `AgentService.CreateAsync` and `UpdateAsync`; `McpService` register, approve, update tool, disable, delete and drift (`StartCheckedAsync`); `McpGatewayService` publish, update and unpublish.

Order, chosen for safety, and why:
- Giving a permission (create a token or agent, approve a server, publish a tool, loosen a tool): one save with its record; if it fails nothing is stored and nothing is returned (no token secret). The call fails with 500.
- Taking a permission away (revoke a token, disable or delete an MCP server, unpublish a tool, a drifted server): **blocked in memory first**, then one save with the record. If the save fails, nothing is stored, the block stays in this program until it restarts, and the Owner gets a 500 whose message says "NOT stored", what is blocked meanwhile, that after a restart the permission is back, and to do it again (`ChangeNotStoredException`). It is never shown as done. Reason for choosing this and not "store first": a permission must not stay open because a record could not be written; and not "store without the record if the record fails": that is exactly the state this item removes. The cost, stated: if the program is restarted before the Owner repeats it, the permission comes back (a revoked token works again). The error message says so. A drifted server is also found again at the next start of its container, so a drift that could not be recorded cannot keep a drifted server running.
- A tightening edit that is not a removal (tool risk or auto-allow changed to a stricter value) is only atomic; if it fails the call fails and the old, looser setting is still stored. This is reported as an error, never as done.

Tests, `PermissionAtomicityTests` (12): 11 failed on the old services, 1 passed and is a guard (a drift that can be recorded is stored with its record). They include the three API cases above, `A_drifted_server_stays_blocked_in_memory_even_when_the_drift_cannot_be_recorded` (the Owner's required test), and the revocation test (the token is refused at once, the API answers 500 with "NOT stored", the row is unchanged, no record, the repeat succeeds with exactly one record).

Triage of the other services (each: can the gap cause an unauthorized or misleading state?). Fixed, `TriageAtomicityTests` (9 tests, all 9 failed on the old code):
- `TaskEngine.FinishAsync` (carries the execution result): the result and `task_finished` are one save; a task whose result cannot be recorded stays `Running`, is never `Succeeded`, and is `Interrupted` at the next start.
- `TaskEngine.ProcessAsync` start: `Running` and `task_started` are one save; if it fails the task stays `Queued` and does not run.
- `TaskService.CreateAsync`: a task stored without `task_created` would be queued again at the next start and run unrecorded. Now one save. `CancelAsync` (before start): one save.
- `TeamService` create, update, delete (decides who develops and who reviews), `ScheduleService` create, update, delete (a standing permission to run an agent), `WorkspaceService` (the folder an agent may work in; the empty folder made for it is removed if the save fails), `DocReviewService` create and approve (the Owner's approval), `WikiService` page write and delete (the page is memory an agent reads later).
Accepted as they are, with the reason:
- `ScheduleService.RunAsync` (`schedule_fired`, `schedule_skipped`, `schedule_failed`): the task it creates has its own atomic `task_created` record; the next run time is advanced first, so making the link record atomic would let a failing record fire the schedule again at every tick. A missing `schedule_fired` only loses the link between schedule and task.
- `DocReviewService` answers, cancel, delete, round and failed records, `DocReviewService.MarkInterrupted`: Owner text input or removal on documents that grant nothing, and internal runner progress; a missing record cannot enable an action.
- `WikiService.RestoreAsync` (`wiki_page_restored`): the restore goes through `WriteAsync`, whose record `wiki_page_written` is atomic; the extra record only names the version restored from.
- `WorkItemService` `verification_unavailable`, `graph.start_refused`, `graph.confirm_refused`: records of a refusal or an observation, no state changes with them.
- Records of observations without state (`tool_*`, `policy_decision`, `model_turn`, `mcp_probe`, `container_run`, `provider.*`, `access_token.used`, `mcp_gateway.call`): nothing is stored with them; a failed record fails the call that wrote it. Not changed.
- `provider_key.set/reset/removed` in `Endpoints.cs`: the key is a file in the data folder, not a row, so one save cannot cover both; a key stored without its record is an Owner-only action on the Owner's own machine and shows in the key list. Accepted, limit stated.
Full backend suite after this item: 873 passed.

Note on the branch and PR #28: while this work was running, the Owner's account merged pull request #28 into `main` at 09:13 UTC (merge `9ac27d7`, taking the branch as of `3d5cec9`). That merge contains everything of work order 3 (up to `04e3944`) and a merge of `main` into the branch (`3d5cec9`: the product tour, owner settings and UI motion, 48 files, with `src` changes in `OwnerConfigService`, `WorkspaceManager`, `GitService`, `SettingsEndpoints`, `PathRules`; these are not M1 work and were not audited here except where the item 2 inventory lists them). It does not contain work order 4: item 1 (`94c356c`) and item 2 are on `feature/m1-integrity-foundation` only, and PR #28 is closed as merged, so there is no open pull request for them. I did not open one. After the merge I merged `main` (`8f02a98`, which put vite back to `^6` and removed the motion recordings) into the branch with no conflicts. `docs/product-tour.mp4` is a screen recording of the real running instance (it shows real data); the Owner decides whether it belongs in the repository.

## Work order 4, item 2: file paths

`BlobGuard` is for SQLite BLOB values (work order 3, fix 1). File paths are guarded by `PathGuard` (what is allowed) and, since this item, by `SafeFs` (how it is used).

### Finding (High): a folder swapped for a link between the check and the use escaped the workspace

Documented in `docs/04` as a "very small window". Tested as the order asks. Test `PathRaceTests`: one thread swaps a folder inside the workspace and a link to a folder outside it atomically (`renamex_np` on macOS, `renameat2` on Linux) as fast as it can, while other threads run the exact steps of the write tool (`PathGuard.Resolve`, then the atomic write). On the code at `37ab089` a file appeared outside the workspace within 3 to 5 attempts, every run (a write of file content and its temporary file to the folder outside). Reads and listings through the same tools leaked too: in a control run of 6 seconds with the path-based read and listing, 8,454 of 81,934 reads returned the outside file's content and 1,622 of 79,116 listings showed names from the outside folder. Condition: another process on the same machine must be able to change the workspace folder while a task runs (a container never sees the live workspace, and the agent's own tools cannot create links). So this is a local-attacker finding; it is rated High because the order says so for an escape from the workspace, and because both writing and reading were affected.

Fix (`src/Autonomix.Platform/Workspace/SafeFs.cs`): the workspace root is opened once, then every folder and the file are opened relative to the folder before it with `O_NOFOLLOW` (`openat`), a link anywhere is refused, files are created with `O_EXCL` in the opened folder and renamed with `renameat` inside it, and listings come from the opened folder's descriptor (`fdopendir`). Used by: `list_files`, `read_file`, `search_files`, `write_file`, `replace_in_file` (`FileTools.cs`), the Owner's two workspace routes (`WorkspaceService.List` and `View`), and the run snapshot copy (`ContainerRunner.Snapshot`). `PathGuard.Resolve` still decides what is allowed and is still called first. Unix only (macOS, Linux; the Linux flags for x86-64 and arm64 are set); elsewhere the old path-based code is used and the residual risk stays as documented.

Result after the fix, same loops, 8 seconds each (macOS arm64, local disk): writes 257,618 attempts, 66,425 swaps, 46,869 written inside the workspace, 210,749 refused (the check or a link found), **0 files outside**; reads and listings 38,711 and 38,513 through, 77,559 swaps, **0 leaks**; snapshots 789 completed, 11,714 refused because a link was found, 75,378 swaps, **0 outside files in any snapshot**. The old code was not re-run for the snapshot (it has the same pattern; no control number). Not a proof that no escape exists: the loops show none was found in these attempts. Also found: `PathGuard.Resolve` itself throws `FileNotFoundException` when an entry vanishes under it; that fails the call, nothing is written, accepted. Remaining limits: the root folder itself is opened by path (the platform chose it and canonicalised it; replacing the whole root while a task runs is not covered); `ListFiles` on a very large folder reads names for the whole folder before cutting at 200.

### Inventory: every place that opens, writes, moves or deletes a file, or starts a process with a path

| Place | Who controls the path | Check that applies |
|---|---|---|
| Agent tools `list_files`, `read_file`, `search_files`, `write_file`, `replace_in_file` (`FileTools.cs`) | The model (untrusted text) | Policy engine, then `PathGuard.Resolve` at the decision and again at use (`Recheck`): control characters and backslashes refused, absolute and `~` refused, `..` refused, `.git` (also look-alikes) and secret-looking names refused, a link at any step refused, write roots checked, must stay inside the root; then `SafeFs` opens every step without following links |
| Owner routes `GET /api/workspaces/{id}/files` and `/file` (`WorkspaceService.List`, `View`) | The Owner (query string), or anyone with the Owner token | Same `PathGuard.Resolve`; `SafeFs`; hidden names and links not listed; view size capped |
| Sandbox workspace folder (`WorkspaceService.CreateSandboxAsync`) | Name from the API, not used in the path | Folder is `<data>/workspaces/<generated id>`; root canonicalised; removed again if the record cannot be saved |
| Worktrees (`WorkItemService` creating the path, `GitService.AddWorktree`, `WorkspaceService.RegisterWorktreeAsync`) | The platform: `<data>/worktrees/<work item id>` | Must be empty; `RegisterWorktreeAsync` requires `PathGuard.IsInside(worktrees root)` |
| Repository paths for a project (`GitService.IsAllowedRepoPath`, `CreateProjectAsync`) | The Owner (API) | Canonicalised, must be inside an allowed repository root; submodules and shared object stores refused; the clone folder is never overwritten (`GitService`, "already exists") |
| Git processes (`GitService` through `SafeProcess`) | Arguments from the platform; the working folder is a canonical repo or worktree | Argument list, no shell, a minimal environment with the global and system git configuration switched off and prompts disabled, a private git home (`<data>/githome`); the arguments are built by the platform from stored values |
| Run snapshots (`ContainerRunner.Snapshot`, `<data>/runs/<run id>/ws`) | The platform copies a worktree or sandbox | Links, `.git`, secret names and `.ax-` temp files skipped; limits on size and file count; `SafeFs` (new); the container mounts only the copy, read-only (`--mount ...,readonly`, `--read-only`, `--network none`, `--cap-drop ALL`); the run folder is deleted afterwards |
| Container and MCP container processes (`ContainerRunner`, `McpContainer` through `docker`) | Image and command come from the Owner's run profile or MCP server record | Image must exist locally and match the pinned id; argument list, no shell; for runs, no host folder mounted except the snapshot (MCP containers: not checked for mounts here); MCP records validate name, image reference, command and environment names (`McpService.Validate`) |
| Provider key files (`ProviderKeyStore`: `provider-keys.json`, `secrets.key`) | Fixed names in the data folder | Written through a temporary file and renamed, mode 0600; a folder in place of a file is refused; a reset renames to numbered backups and never deletes |
| API token file (`ApiApp`) | Fixed name in the data folder | Created once, mode 0600 |
| Evidence checkpoint file and its temporary files (`CheckpointFile`, `CheckpointBaseline`) | Fixed name in the data folder; temp name is a generated id | Temp file `CreateNew` then rename; stale temps removed only under the instance lock |
| Checkpoint export and check (`EvidenceCli`, command line) | The person at the terminal (`--export <file>`) | Not restricted by design: it is the Owner's own command. The file is created with `CreateNew` (an existing file is never overwritten) and the parent folder must exist; nothing is exported while the evidence check fails |
| Database file, upgrade copies and partial files (`AutonomixDb`, `SchemaVersion`) | Derived from the configured data folder | Names built from the data folder and fixed suffixes (`.before-upgrade-v<n>-<time>`, `.partial-*`); an upgrade works on a copy and renames it into place; stale partial files removed at start |
| Instance lock files (`InstanceLock`, `FolderLock`) | Fixed name in the data folder; the folder itself | Described in fix 3 |
| Kickoff documents (`DocReviewService`) | The Owner and the models (names and text) | Stored in the database only; no file is opened for them. Document names are reduced to `a-z 0-9 . _ -` after dropping any folder part (`NormaliseName`, 80 characters) |
| Kickoff export download name (`GET /api/kickoff/{id}/export`) | The review title (Owner) | Goes through `NormaliseName` into the download file name; the response is a download, nothing is written on the server. Tested with a title of `../../../etc/evil` |
| Wiki pages (`WikiService`) | The agent (page path) and the Owner | Logical keys in the database, not file paths: 1 to 120 characters of `a-z 0-9 - _`, at most 4 parts (`NormalizePath`); no file is opened |
| Owner configuration file and its `.prev` copy (`OwnerConfigService`; arrived with the merge of main) | The Owner (repository roots, workspace root) | `PathRules`: absolute only, no traversal, not too broad, canonical paths stored; written to a temporary file and renamed; the change is undone if its record cannot be written. Not audited further here |
| Project registration from a source repository (`WorkspaceManager`; arrived with the merge of main) | The Owner | Clone must be inside an allowed root, distinct from the source, no remote to the source, no shared objects; the source is fingerprinted before and after. Not audited further here |
| Static web files (`wwwroot`) | The URL | The framework's static file middleware on a fixed folder |

### Hostile paths through the API

`HostilePathApiTests` (28 tests, guards: they passed on the old code, which I had also checked by hand): 25 hostile paths (`..`, encoded `..`, absolute, `//`, backslash forms, `~`, links to a file and to a folder, a link inside a folder, `.git`, upper-case `.GIT`, `.env`, NUL, a 500-character name), each sent in two encodings (normal percent-encoding and every character percent-encoded), against both workspace routes. Every answer is 400, 403 or 404, never 500, and no body holds the outside secret, its name, the `.env` value or the `.git` content. A plain path still works, and links, `.git` and `.env` are not listed. A workspace named `../../evil` gets a folder named by its id inside `<data>/workspaces`. A review titled `../../../etc/evil` is exported under a plain `.md` name.


### Finding (Low, found in review): a FIFO in the workspace hung listing, search and snapshot

`SafeFs.List` opened every entry that was not a folder or a link, and `open(O_RDONLY)` on a FIFO waits for a writer. `list_files`, `search_files` and the run snapshot hung (reproduced by the reviewer on Linux; here on macOS). Fix: `SafeFs.OpenRead` opens with `O_NONBLOCK` (0x4 on macOS, 0x800 on Linux) and then calls `fstat` on the opened descriptor, accepting regular files only (`st_mode` read at its offset for macOS, Linux x86-64 and Linux arm64; an unknown architecture refuses). `d_type` is not used to decide. `read_file` on a FIFO is refused, a listing shows no FIFO as a file, a snapshot leaves it out. Tests `FifoTests` (4: list, read, search walk, snapshot, each with a 5 s limit): all 4 hung before the fix and pass after it.

### Round 2 remediation (audit of `2e4a65b`)

**Finding 1, "Linux ARM64 open flags are wrong": not confirmed; the values were right and are now pinned.** The audit expected `O_NOFOLLOW=0x20000` and `O_DIRECTORY=0x10000` on arm64. Those are the x86-64 values. Printed by gcc in native containers (`gcc:latest`): linux/arm64 `O_NOFOLLOW=0x8000 O_DIRECTORY=0x4000 O_NONBLOCK=0x800 O_CLOEXEC=0x80000 O_CREAT=0x40 O_EXCL=0x80`, `st_mode` at offset 16; linux/amd64 `0x20000 0x10000 0x800 0x80000 0x40 0x80`, offset 24. (arm64 keeps the older ARM values for those two flags instead of the asm-generic ones.) Proof at runtime: on linux/arm64 (Ubuntu 24.04, aarch64, native container on an Apple-silicon host) the tests pass with the current values (96 of 96), and with the audit's values 8 tests fail, among them the symlink-escape and hostile-path tests, because the safe open then follows links. Changes: the flags moved into `SafeFsAbi` (one table per macOS, Linux x86-64, Linux arm64; any other combination returns no table and `SafeFs.Supported` is false, so nothing is guessed); 32-bit ARM, which the old code treated as arm64 for the flags but could not read files on (the `fstat` offset was unknown), now uses the path-based code like Windows. Tests `SafeFsAbiTests`: pinned values per platform, no table for 11 other combinations, and live tests (link to a file or a folder outside the workspace refused for read, list and write; link in the middle of a deeper path). The folder-swap race tests (`PathRaceTests`) are unchanged and ran on macOS arm64 and linux/arm64.

**Finding 2, evidence id reuse: confirmed.** Ids were `max(newest row, checkpoint id, latched mark) + 1`. With the checkpoint missing or unreadable, only the surviving rows counted, so deleting the newest row made its id come back (the chain walk still reported a gap, but the id was reused). Fix: a second file, `evidence.highwater` (`HighWaterFile`, `EvidenceHighWater.cs`), written atomically after each commit and never lowered or replaced when unreadable; ids are now above it too. If the checkpoint is missing (schema 2 or later) or unreadable and the high-water file is not usable either, `AppendAsync` throws `EvidenceIdUnavailableException` before anything is stored, with the recovery steps in the message. Nothing is recreated, reset or deleted. Existing behaviour is unchanged: a missing or unreadable checkpoint is still reported, never recreated, and appends continue while the high-water file is good. Tests `EvidenceIdReuseTests` (12): missing and unreadable checkpoint with the newest row deleted; both files unusable (refused, nothing stored or created); recovery from an export; failed checkpoint write then a deleted row; restart after a failure; failed high-water write; failure and cancellation before the commit (no id burned, no false gap); the window after the commit (guard); unchanged behaviour with a good checkpoint; unreadable high-water file with a good checkpoint. Against the old service 9 of the 12 fail.


## Work order 4, item 3: CI

Evidence read from `.github/workflows/ci.yml` (one workflow, three jobs: `privacy`, `web`, `backend`):

- Top-level `permissions: contents: read`, no job widens it.
- No `secrets.*` anywhere and no `pull_request_target`; the workflow runs on `pull_request` and on pushes to `main`.
- Four actions (`actions/checkout`, `setup-node`, `setup-dotnet`, `upload-artifact`), every one pinned to a 40-character commit SHA with the tag in a comment. **Confirmed against the upstream repositories by the reviewer** with `git ls-remote` on the tags: checkout v7.0.1, setup-dotnet v6.1.0, setup-node v7.2.0, upload-artifact v7.0.2; all four match. (My own lookups through the GitHub API had answered 404, so I could not confirm them myself.)
- Uploaded test log: the `backend-test-results` artifact (`backend.trx`) and the full job log of a green run (`5c716d4`, run 50012192264) were downloaded and scanned with the token and key patterns of `scripts/privacy_scan.py`. No GitHub token, no `amx_pat_` token, no provider key and no private key. The only hits are the test fixtures' own fake key-shaped values, which appear in test names and are in the repository anyway (an AWS-style id, an OpenAI-style key and a private-key stub). The runner's own home path is in the trx file.
- New check `scripts/check_pinned_actions.py` (job `privacy`): fails for an action not pinned to a full SHA (a tag, a branch or a short SHA), for a missing or non-read-only top-level `permissions`, for `pull_request_target`, and for any secret other than `GITHUB_TOKEN`. `--self-test` proves it finds each of seven bad variants and passes a good file. Command: `python3 scripts/check_pinned_actions.py --self-test && python3 scripts/check_pinned_actions.py` (1 workflow file, 0 problems). It is a guard: the workflow already met the rules, so there was no failing case on the old workflow.
- CI on this branch does not run on a plain push. It runs on a pull request: draft PR #36 exists for that.
- Main's CI was red at `9ac27d7` and `8f02a98`, and so was this branch's run at `ff99687`, on three tests that came from the Owner-settings merge, not from M1: `OwnerSettingsPathSecurityTests.The_home_folder_the_data_folder_and_its_internals_are_not_acceptable_roots`, `...A_root_cannot_overlap_a_registered_source_repository` and `WorkspaceManagerTests.Source_and_workspace_must_be_separate_and_the_workspace_must_be_an_allowed_root` (on Linux the temporary data folder is shallower than three levels, so `PathRules` answered "too broad" before the message the tests expect). The other session fixed them in PR #35 (`c2a3942`), which I merged into this branch without changes of mine; the allow-list entries for paths that PR removed were dropped as stale.

## Work order 4, item 4: runtime readiness

**Full path over HTTP** (`RuntimeFullPathTests`, 2 tests, both guards: they passed the first time, on code that already behaved this way). The real API (`ApiApp.Build`, with a new optional `services` argument so a test can replace the model provider; the program passes nothing), real routes and tokens, a real git repository and a real container, the scripted model. Test 1: project, task graph (two tasks, one dependency), a dependent that is refused while its prerequisite is open, work item, developer, platform verification (container), review, audit, Owner accept (merges nothing; the dependent stays `Locked`), a hand-made commit and `git merge` in the disposable repository, `confirm-merged`, the dependent `Available`; the evidence chain verifies; "ready" has a `verification_passed` record (Verified) for exactly the diff that was reviewed. Test 2: a token with every scope the program can give (`read`, `tasks:create`, `work-items:run`, `mcp:invoke`) is refused (403 or 401) on ten routes: deciding an approval, accepting, confirming a merge, linking a work item to a node, adding a node, adding a dependency, changing a node, changing an agent's grants, creating an agent, creating an access token; an agent that only claims success is never `ReadyForOwner`, has no `verification_passed` record, and cannot be accepted. Command: `AUTONOMIX_REQUIRE_DOCKER=1 dotnet test tests/Autonomix.Tests --filter "FullyQualifiedName~RuntimeFullPathTests"`: 2 passed.

**Containers left behind** (source method `ContainerRunner.RemoveLeftoversAsync`, called from `ApiApp.InitialiseAsync` under the instance lock). Every run container now carries the label `autonomix.data=<24 hex of SHA-256 of the canonical data folder path>`. At start, containers with that label are listed, the label is read again from each container itself, and only then is it removed (`docker rm -f` by id, never by name). Containers of another folder, containers with no label (also those named `ax-...`) and containers with a different label key stay. The folder `<data>/runs` is emptied (nothing can be running under the lock). Docker missing is not an error. Tests `ContainerLeftoverTests`: (1) only the labelled container is removed; four are made the way a verification starts them (same arguments, detached): this folder's, another folder's, an `ax-` name with no label, a different label key; (2) the real start-up removes this folder's container and leaves the foreign one; (3) the label follows the canonical path (a link, a `..`). Failing first: with the start-up call removed, test (2) fails ("the container this folder left behind is still running after start"); with it, 3 of 3 pass. A SIGKILL during a verification was not performed on a live verification: the leftover is made with the same arguments and left running, which is what a kill leaves. MCP server containers (`DockerMcpSessionFactory`) are **not** labelled and not cleaned up; they live as long as the process and a kill leaves them.

**Real model, ten attempts** (`OllamaMeasurement`, a measurement, no prompt or code changed; runs only when `AMX_OLLAMA_MEASURE` names a result file). Local Ollama 0.40.21, default model `qwen2.5:7b` (already on the machine, nothing downloaded), throw-away data folder and repository (the `calc-demo` bug), the real API, real containers, the shipped agents and prompts. Attempt, final status, seconds: 1 ReadyForOwner 39; 2 ReadyForOwner 34; 3 ReadyForOwner 34; 4 ReadyForOwner 32; 5 ReadyForOwner 34; 6 ReadyForOwner 34; 7 ReadyForOwner 35; 8 ReadyForOwner 34; 9 ReadyForOwner 31; 10 ReadyForOwner 39. All ten: platform verification passed, reviewer verdict `pass`. No failure reasons, because there were no failures. What "ReadyForOwner" means: the container tests passed on the developer's change and a reviewer model found no blocking issue. I did not read the ten diffs, I did not run the audit or the Owner decision, and ten tries on one small bug is not a success rate for real work.

## Work order 4, item 5 (workstream D): kill and restore

`SchemaKillAndRestoreTests`, 2 tests, guards (the upgrade code was not changed; they passed the first time). (1) The real program (child process) on a copy of the 1ad066d fixture is killed with SIGKILL 0, 150, 300, 350, 380, 410, 440, 470, 520, 600, 800, 1000, 1500 and 2200 ms after it starts. After each kill the stored version is 0, 1 or 2 (the end of a whole step; in the last run 5 of 14 kills landed before the upgrade finished, and the version seen varied between runs because the window is a few hundred milliseconds wide). Then a normal start: the version is current, the schema equals a freshly created database, and every legacy row is present. The window is narrow and the kills are not aimed inside a step; a kill inside a step is covered by `SchemaSafetyTests` (a step that fails, a copy being written, a kill between the tables and the version stamp). (2) A before-upgrade copy: after a normal upgrade, `autonomix.db.before-upgrade-v0-<time>` exists, has version 0, holds every legacy row (compared as text, table by table) and no `.attempt` file is left. The restore procedure of `docs/09-CONFIGURATION.md` (stop, copy over `autonomix.db`, delete `-wal` and `-shm`, move `evidence.checkpoint` aside) was followed on a throw-away folder: the program starts, upgrades the restored copy again, `GET /api/evidence/verify` answers `ok`, a read and a write route answer, and the moved checkpoint is still there. Command: `AUTONOMIX_REQUIRE_DOCKER=1 dotnet test tests/Autonomix.Tests --filter "FullyQualifiedName~SchemaKillAndRestoreTests"`: 2 passed. Not done: a restore of a database that holds a long history (the fixture is small), and a restore without moving the checkpoint aside (the documented outcome is a latched evidence failure; not re-run here).

Full suite after these commits: `AUTONOMIX_REQUIRE_DOCKER=1 dotnet test tests/Autonomix.Tests` gives 960 passed, 0 failed, 0 skipped (3 m 48 s).
