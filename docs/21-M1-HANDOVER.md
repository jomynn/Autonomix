# M1 handover (work orders 3 and 4)

For the Owner and the independent auditor. **Nothing here says M1 is verified.** The auditor decides that. Where a point has no proof it says "not met" or "not run". Full detail and the inventories are in `docs/20-M1-INTEGRITY-REPORT.md`. The text of the mission itself was not on disk, so the acceptance table follows its workstreams A to H as listed in `NEXORA-M1-WORK-ORDER-4.md`.

Branch `feature/m1-integrity-foundation`, last commit when this was written: see `git log`. PR #28 was merged into `main` by the Owner's account at 09:13:33Z on 2026-12-17 (merge `9ac27d7`), in the middle of this work; it contains work order 3. Work order 4 (items 1 to 5) is **not** in `main`: it is in draft PR #36, which I opened so that CI runs on the branch (CI does not run on a plain push).

## 1. Implementation

| Item | Root cause | Change | Main files | Tests (failing first unless "guard") |
|---|---|---|---|---|
| WO3 fix 1: a BLOB read as a typed value | A cell of storage class BLOB could be read as text or a number and decide a status | `BlobGuard` throws on every typed read of a BLOB; startup seed, doc-review recovery and checkpoint baseline refuse it | `BlobGuard.cs`, `AgentService.SeedDefaultsAsync`, `DocReviewService.MarkInterruptedAsync`, `CheckpointBaseline.Head` | `BlobTypedReadTests`, `BlobStartupTests`, `BlobInventoryTests` (generated inventory), `BlobPinTests` (pins are guards); suite 813 at `031e2f7` |
| WO3 fix 2: approval lifecycle | Request, consume, expiry and restart each saved the approval, the task and the evidence separately | Each is one atomic save with its record; new `approval_consumed`, `approval_expired_by_restart`; a stored decision is reported as that decision | `ApprovalService`, `TaskEngine.RecoverAsync` | `ApprovalLifecycleTests` (10): old code 7 of 9 failed; the decision/expiry race came from CI and has its own deterministic test |
| WO3 fix 3: the lock survives deleting its file | The instance lock was on a file; deleting it let a second instance in | A second lock on the folder (`flock`, close-on-exec) held with the file lock | `FolderLock.cs`, `InstanceLock.Acquire` | `FolderLockTests` (11): with the folder lock off 6 of 9 in-process tests failed; without close-on-exec that test failed |
| WO3 proof 4: checkpoint fault injection | Only I/O errors were caught around the checkpoint write | Every exception is caught; five injected stages | `EvidenceCheckpointStore.Write` | `CheckpointFaultTests` (18): 1 failed on old code (any exception), 17 are guards |
| WO3 proof 5: privacy | Nothing scanned the tracked files | `scripts/privacy_scan.py` with allow list and self-test; CI job | `scripts/`, `ci.yml` | self-test; scan: 305 files, 0 not allowed, 43 allowed with reasons, 0 stale, 1 SQLite database, 261 columns |
| WO4 item 1: permission changes stored with their record | Token, agent, MCP and gateway changes and triage cases saved the change and the record apart; a failed record left the change in place | Create, update, disable and delete are one atomic save with the record. Where a right is taken away (revoke, disable, delete, unpublish, drift) the block is applied in memory first, then saved; if the save fails the call says "NOT stored" (`ChangeNotStoredException`, HTTP 500) | `AccessTokenService`, `AgentService`, `McpService`, `McpGatewayService`, `TaskEngine`, `TaskService`, `TeamService`, `ScheduleService`, `WorkspaceService`, `DocReviewService`, `WikiService` | `PermissionAtomicityTests` (12: 11 failed on old code, 1 guard), `TriageAtomicityTests` (9: all 9 failed on old code) |
| WO4 item 2: file paths | **High, reproduced:** a folder swapped for a symlink between the check and the use escaped the workspace within 3 to 5 tries; path-based reads leaked in 8,454 of 81,934 reads | Directory walk with `openat` and `O_NOFOLLOW`; atomic write with `O_EXCL` temp and `renameat`; list with `fdopendir` | `Workspace/SafeFs.cs`, `FileTools.cs`, `WorkspaceService.List/View`, `ContainerRunner.Snapshot` | `PathRaceTests` (3 stress; after the fix: 257,618 write attempts and 66,425 swaps, 0 outside files; 38,711 reads and 38,513 listings, 0 leaks; 789 snapshots, 0 leaks), `HostilePathApiTests` (28 guards) |
| WO4 item 3: CI | (evidence only) | `scripts/check_pinned_actions.py` plus a CI step | `scripts/`, `ci.yml` | self-test (7 bad variants found); a guard on the workflow |
| WO4 item 4: runtime | Leftover containers after a kill; no HTTP full-path test | Label `autonomix.data=<hash of the data folder>` on run containers; removal at start under the lock, by label read from the container; `ApiApp.Build` takes an optional `services` argument for tests | `ContainerRunner.RemoveLeftoversAsync`, `ApiApp.cs` | `ContainerLeftoverTests` (3; the start-up test failed with the call removed), `RuntimeFullPathTests` (2 guards) |
| WO4 item 5 (D) | (evidence only) | none | none | `SchemaKillAndRestoreTests` (2 guards) |
| M1-R8: nine findings of the review of PR #36 | Listed one by one in docs/20 "M1-R8" | Changes that are refused in memory first are stored even if the request is closed; a cancel and a start cannot overwrite each other; the snapshot is complete or the run fails and names the file; a slow client holds nobody up; a cut request leaves no work item stuck | `AccessTokens.cs`, `McpService.cs`, `McpGatewayService.cs`, `TaskEngine.cs`, `TaskService.cs`, `SafeFs.cs`, `ContainerRunner.cs`, `WorkItemService*.cs`, `ApiApp.cs`, `Access.tsx` | `ReviewFixTests.cs`, `tokenAction.test.ts`: red on `bfa880b` except the guards; results in docs/20 "M1-R8" |

## 2. Verification

Commands (Docker running, Node 24):

```
AUTONOMIX_REQUIRE_DOCKER=1 dotnet test tests/Autonomix.Tests      # 960 passed, 0 failed, 0 skipped, 3 m 48 s (local, at aa18422)
(cd web && npm ci && npm test)                                     # 21 of 21 (last run before the last commits; no web file changed since)
python3 scripts/privacy_scan.py                                    # 305 files, 0 not allowed, 43 allowed, 0 stale
python3 scripts/privacy_scan.py --self-test
python3 scripts/check_pinned_actions.py --self-test && python3 scripts/check_pinned_actions.py
```

Fault-injection and stress results are in the table above and in docs/20: checkpoint faults (18 cases, five stages, I/O error, process death, cancellation, a latch that cannot be written); path races (counts above); lock (11 cases including a child process exiting with code 3 and a deleted lock file); schema kills (docs/20, item 5). Kills at 14 moments of an upgrade left a whole step each time (versions 0, 1 or 2 seen) and the next start gave the schema of a new database with every legacy row.

CI (`https://github.com/jomynn/Autonomix/actions/runs/<id>`): `031e2f7` run 50011272709 success; `5c716d4` run 50012192264 success; `1a9fae0` run 50013318235 failed (the approval race, fixed in the next commit); `ce3a22b` run 50015200115 backend and web green, privacy failed (scanner scanned itself, fixed); `ff99687` run 50021329341: privacy and web green, backend failed on three tests that are not M1 (below); `aa18422` run 50024552103 cancelled (replaced by the next push); `fb3f933` run 50024912122: backend and web green, privacy red (stale allow-list entries, below). The run after the merge of main is named in the final message.

Main's CI was red (`9ac27d7`, `8f02a98`) on three Owner-settings tests that failed on Linux only (the temporary data folder is shallower than three levels, so `PathRules` answered "too broad" first). They are not M1. The other session fixed them in PR #35 (`c2a3942`); I merged main into the branch and changed none of those files. The run at `fb3f933` had backend and web green and privacy red, because the allow list held entries for paths PR #35 removed; those entries are dropped in the next commit.

**Not run, and why:** the real data folder (forbidden); Windows (no machine; the lock and the safe-open code are Unix code, other platforms use the old path checks); a network file system (the lock is documented as not trustworthy there); a SIGKILL of a live verification (the leftover is made with the same container arguments instead); the audit and Owner decision on the ten Ollama runs; the action SHAs against upstream by me (the API answered 404; the reviewer compared them afterwards, see the limitations table).

## 3. Limitations register

| Risk | Impact | Reason | Next action |
|---|---|---|---|
| **Owner decision `durable`:** access-token revocation is stored in `RevokedAt` and does not depend on the evidence record | A failed save is REVOCATION_FAILED (HTTP 500): this program refuses the token, but after a restart it works again until the Owner repeats the revoke. A failed evidence record leaves the token revoked (HTTP 200, `evidenceRecorded:false`). Open connections and requests in progress of the token are cut by the revoke and no change they ask for is stored or sent after it is acknowledged; only the closing of what they had started is, docs/20 "M1-R8" (R5-01 and R5-02, fixed; short delay between the revoke and the close; a file written by a request that already started is not undone, docs/20 "M1-R5-FIX-02"). Agent runs already created continue; the Owner can cancel them. A database restore from before the revoke brings the token back | Revocation must survive a restart; it must not depend on evidence | None open. (Other permission takeaways, MCP and gateway, keep the in-memory-first rule)|
| Records that stay a separate save (`schedule_fired/skipped/failed`, doc-review answers/cancel/delete/round/failed, `wiki_page_restored`, WorkItem refusal records, observation records, `provider_key.*`) | A change can exist without its record or the reverse | Each has a reason in docs/20 (an observation, or the change is the record) | Review the list in docs/20 |
| **Owner-accepted limit (`accept_limited`):** privileged tampering with the local database | Someone who can write the SQLite file can change Evidence records and the `EvidenceTail` row together; if the checkpoint and high-water files are also changed, or no export covers the changed part, it is not detected. Local crash consistency, accidental truncation detection and external checkpoint comparison are separate, tested claims (docs/04) | A marker written before the commit cannot tell a stop before the commit from a commit followed by a deletion; the Owner decided no new external anchor is added | Keep exports of the checkpoint (`--export-checkpoint`) somewhere the data folder's machine cannot change, and verify with `--verify-checkpoint` |
| A restored version 2 copy needs the files kept beside it | Without them a restored version 2 database reports a missing checkpoint for good | A missing checkpoint is never recreated at version 2 or later | docs/09: put back the files from `<copy>.evidence`. Copies made before this version have no such folder |
| A missing `EvidenceTail` row (schema 3) fails the check and refuses new evidence | Features that record evidence fail until the Owner restores a good database | The row is never recreated: that would hide a removal | docs/09 restore procedure |
| Stops at the append stages are injected in one process, not by killing a real process at each stage | The files left on disk are what a death leaves, but no real kill at the exact instruction was done | The app has no test-only switch in production code | Six random real kills while three writers append (`RestoreHighWaterTests`) also verify clean |
| Evidence id high-water file is written after the commit | A process death between the commit and the file write leaves the file one id behind. If that one row is then also deleted while the checkpoint is gone, its id could come back | Same rule as the checkpoint: it follows the log and never leads it, so a failed save burns no id and the chain has no false gap | None; an export of the checkpoint remains the stronger record |
| Evidence refused when neither the checkpoint nor the high-water file can be used (schema version 2 or later) | `EvidenceIdUnavailableException`: nothing is stored, so features that record evidence fail until the Owner restores the checkpoint | Better than guessing an id from the rows that are left | Stop the app, restore `evidence.checkpoint` from the last export (check it with `--verify-checkpoint`), start the app. Nothing is recreated or reset automatically |
| macOS on Intel (x86-64) row of `SafeFsAbi` was never run | A wrong guess there would refuse every file read, or accept the wrong file type | No Intel Mac, no x64 .NET, and the Command Line Tools here cannot link x86-64. The row follows Apple's header (`fstat$INODE64`) | Run `SafeFsAbiTests`, `FifoTests` and `FifoToolTests` on an Intel Mac, or remove the row |
| Restoring an older copy needs both `evidence.checkpoint` and `evidence.highwater` moved aside | With `evidence.highwater` left in place a database below schema 2 refuses to start (exit code 5, the message names the files); a database already at version 2 or later is not checked at start, and its evidence check reports a failure | Without that, ids would be numbered above the file and leave a permanent gap | docs/09, "Restoring a before-upgrade copy" |
| `SafeFs` is used only on macOS and Linux with x86-64 or arm64 | Other systems and architectures (32-bit ARM, RISC-V, PowerPC, s390x, Windows) use the path-based checks and keep the documented residual race | Flags and `struct stat` were verified only for those four combinations; an unknown one gets no table instead of guessed flags | Add a row to `SafeFsAbi` with values printed by that system's headers, and a test |
| **`main` (`c2a3942`) does not contain work order 4** | `main` still has the High path race (a folder swapped for a link between the check and the use), and it upgrades the database to version 2 on start | Work order 4 is only on `feature/m1-integrity-foundation` (draft PR #36) | **Do not start `main` on the real data folder yet.** Merge the branch first, after the audit |
| Race fix covers file tools, Owner file routes and snapshots only on Unix. Files are opened with `O_NONBLOCK` and accepted only if `fstat` says regular, so a FIFO in the workspace is refused or left out instead of hanging a listing, a search or a snapshot (`FifoTests`) | On Windows a swapped folder is not stopped by `openat` | `SafeFs` is Unix code | Windows implementation, or state that Windows is unsupported |
| MCP server containers are not labelled or cleaned up | A kill leaves them running | Not part of the verification path; not changed | Label them the same way |
| Container cleanup trusts the Docker label | Someone who can create containers can create one with this folder's label and have it removed | Same user, same machine; no harm beyond removal | None |
| One machine, one local folder | No distributed locking; the lock is not safe on a network file system | Out of scope for M1 | Keep documented |
| Checkpoint is local plus export | Someone who can write the data folder can rewrite both | Out of scope; the export exists to keep a copy elsewhere | Owner's choice of where to keep exports |
| Restore loses everything after the copy | Evidence, work items and decisions written after it | Inherent | Documented in docs/09 |
| Ollama measurement: 10 of 10 on one small bug | Not a rate for real work | One bug, one model, one machine | Wider measurement if the Owner wants one |
| Action SHAs | None: confirmed | The reviewer compared them with the upstream tags using `git ls-remote`: checkout v7.0.1, setup-dotnet v6.1.0, setup-node v7.2.0, upload-artifact v7.0.2. All match | None |
| Leftover folders of mine on the external volume: a folder named `tmp-lockcheck` at the top of the external volume (16 empty subfolders) | Clutter | A test of mine left it; I did not delete it | Owner may delete it |
| `docs/product-tour.mp4` is a recording of the real instance | May show real data | Recorded earlier in this session, merged by the Owner in PR #33 | Owner decides whether to keep it |
| Some older documents name local paths, other projects or the Keychain | Privacy | Listed in the allow list with reasons; not edited | Owner decides |

## 4. Acceptance (workstreams of the mission)

The Definition of Done text of the mission was not available to me; these are the workstreams as mapped in work order 4. "Evidence" means a test or a command named above. None of them is a statement that M1 is verified.

| Workstream | Status | Evidence |
|---|---|---|
| A Approval lifecycle | Done, with tests | `ApprovalLifecycleTests` (10), `AtomicDecisionTests`; CI success at `5c716d4` |
| B Evidence and checkpoint | Done, with tests | `CheckpointFaultTests` (18); `EvidenceCheckpoint*Tests` |
| C BlobGuard and filesystem | Done, with tests; Unix only for the filesystem part | `Blob*Tests`; `PathRaceTests`, `HostilePathApiTests`; inventory in docs/20 |
| D Bootstrap and schema | Done, with tests; kills not aimed inside a step | `SchemaVersionTests`, `SchemaSafetyTests`, `SchemaKillAndRestoreTests` |
| E Lock and startup recovery | Done, with tests | `FolderLockTests` (11), `InstanceLockTests`, `WorkItemRecovery*Tests`, `ContainerLeftoverTests` |
| F State and evidence across services | Done for the listed services; the exceptions are in the limitations table | `PermissionAtomicityTests` (12), `TriageAtomicityTests` (9) |
| G Repository and CI | Done; the action SHAs are confirmed against the upstream tags | `privacy_scan.py`, `check_pinned_actions.py`, CI runs above |
| H Runtime readiness | Done for what was asked; one real-model measurement | `RuntimeFullPathTests` (2), `ContainerLeftoverTests` (3), ten Ollama runs |

## 4b. Backlog (Low)

Found by the audit or while fixing it. None of these is fixed in M1-R5-FIX-02; they are listed so they are not lost.

| Id | What | Why it is Low |
|---|---|---|
| R5-03 | `LastUsedAt` is written for a read token (the touch happens in the authentication path for every kind of token) | It is a timestamp; no security decision reads it |
| R5-05 | A kill between the stored revocation and its evidence record leaves no record of the revocation (the token stays revoked; repeating the revoke writes the record) | The revocation itself is durable; only its record is late |
| (none) | DbContext reuse after a failed save: some services keep using a context after `SaveChangesAsync` threw, with its tracked changes still pending | Not reproduced to cause wrong data; the failing path is rare |
| (none) | After a token expires, the entry of a long-polling hub connection stays in `HubConnections` until SignalR's own connection timeout (the expiry sweep aborts the poll request, and the client's closing request is refused because the token is expired). It is never offered an event and its requests are refused; WebSocket connections are removed at once (tested; server-sent events were not tested for expiry) | Found by `ExpiryClockTests`; no data or event reaches it | 
| (none) | Window between the last application check and the transport: an event already handed to SignalR for a connection may still arrive after a revoke or expiry (`HubEventPublisher` checks block and expiry for each connection right before each hand-off). **Owner decision 2026-12-18: a documented limit, not a merge blocker** (also in docs/04) | The check is as close to the transport as the application can get; the client can only receive what it was already entitled to a moment before |
| (none) | The text "app stopped" is shown while the app is only busy | Wording of a message; no behaviour depends on it |

## 5. Decisions for the Owner

1. (Settled by the other session in PR #35: the three Linux tests are fixed in main.)
2. PR #36 is a draft I opened for CI. Keep it, close it, or merge it after the audit? I did not merge anything.
3. Durable revocation: decided (`durable`); see the limitations row and docs/20 "M1-R4".
4. Whether to keep `docs/product-tour.mp4`.
5. Whether to delete the `tmp-lockcheck` folder.
6. Whether Windows is supported for M1.
7. Whether to label and clean up MCP server containers too.
