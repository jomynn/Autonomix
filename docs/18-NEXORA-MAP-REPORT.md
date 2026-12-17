# NEXORA-DIM-01: final engineering report

Date: 2026-12-16. For the Project Owner and the independent auditor.

## Executive summary

The five-level hierarchy, the strict completion rules and the read-only NEXORA Map are merged into `main` (pull requests #25 and #26). A verification round on 2026-12-17, run on isolated copies of `main` and throwaway databases, found two gaps and one cosmetic defect. **Update:** pull request #27 is merged into `main` (the arrowhead fix is in). Findings A and B are closed on the branch `feature/m1-integrity-foundation` (draft pull request #28), not yet in `main`; see [20-M1-INTEGRITY-REPORT.md](20-M1-INTEGRITY-REPORT.md). See the next section; the sections after it describe the work as first delivered.

## Verification round, 2026-12-17

Base: `main` at `7dc08ff`. Worktree `/Volumes/External/Autonomix-verify`, branch `verify/nexora-map`. Its changes were in draft pull request #27, which has since been **merged into `main`** (not deployed by this report). No production or operational database was read or changed.

A screenshot from the running app shows that the Map renders. That is visual confirmation only. The results below come from tests and scripts that were executed.

### The seven items

| # | Item | Result | How it was checked |
|---|---|---|---|
| 1 | Five-level hierarchy, including SubFeatureItem | PASS | Core tests, new API test, browser check (`aria-level` 5) |
| 2 | Strict completion parsing | PASS for 16 of 17 cases; **FAIL for one** | `A_stored_completion_value_is_read_strictly_...` (NULL, empty, spaces, numbers, wrong case, trailing space, JSON text, other blobs). The column is TEXT, so SQLite stores a number written to it as text: the 17 cases are 16 distinct stored values, and no true INTEGER or REAL is tested. See finding A |
| 3 | Only verified completions unlock | PASS | Same test (dependent stays Locked), core and workflow tests |
| 4 | Confirmation re-checks prerequisites, also under concurrent change | PASS, within one process | New race tests (blocker, deferral, new task) with eight delays each; they fail unless the confirmation wins at least once and is refused at least once. Plus a double-confirmation test |
| 5 | Failed counts, blocked ancestors, deferred failures | PASS | New five-level API test, core tests, browser check |
| 6 | Evidence provenance and chain integrity | PASS for edited and removed records inside the log; **FAIL for removal of the newest records** | New edit and delete tests, existing evidence tests, `verification/tail.txt`. See finding B |
| 7 | Map is read-only, in the frontend and the API | PASS | Map routes are GET only; with the Owner sign-in, reading them changed no table; write methods with a read token are refused. Source check, and a browser sweep of 68 clicks: 130 API requests, all GET |

`PUT /api/nodes/{id}` exists. It is the task graph's Owner write route, not part of the Map, and the Map's code cannot call it.

### Findings A and B (closed on the M1 branch, see docs/20)

The text below is the finding as it stood on 2026-12-17. A: closed by ENH-002 (a BLOB is never read as a stored name; a completion must name a commit id). B: closed by ENH-001 (evidence checkpoint). Both fixes live on `feature/m1-integrity-foundation` and reach `main` only when pull request #28 is merged after an independent review.

**A. A binary database value can read as verified.** A BLOB holding the bytes of `VerifiedMerge` is read as `VerifiedMerge` and unlocks dependents. Only direct editing of the database can write it, and that access can write the plain text just as well. Rejecting it means changing how strict columns are read, which was not done. Other strictly read columns probably behave the same (not tested).

**B. Removing the newest evidence records is not detected. Severity: medium** for the audit trail; it needs write access to the database file. After deleting the last 3 of 24 records, `/api/evidence/verify` answered OK with 21. The check reads from record 1 and keeps no record of where the log should end. This is older than the Map.

Found in review, by reading the code and not run: a new record takes the next free id, so after such a removal it can reuse a removed id with a valid chain. A blocker's cited link to a removed record would then point at an unrelated record with no "missing" mark. A completion record could also be removed while the work item row still says verified; nothing flags the difference. The class comment in `EvidenceService` used to say removals are detected; it now states this limit. Closing the gap needs a decision on where to keep the anchor, ideally outside the database.

### Fixed in this round

The arrowhead on a moving dependency line was drawn at twice the size and ran into its box. One attribute in `web/src/map/views.tsx`. The browser check confirms the attribute is set; it does not measure the drawn size. The saved screenshot `12-flowing-line.png` was taken after the fix and shows a normal arrowhead. The app running from `main` still has the defect until this is merged and rebuilt.

### Runs

| Check | Result | Evidence in `evidence-nexora-dim-01/verification/` |
|---|---|---|
| Full backend suite | PASS, 646 of 646, in 5 runs before the review fixes and in 1 run after them | `test-runs.txt` |
| Compiler warnings | 12, as before | clean `--no-incremental` build; `checks-after-review.txt` |
| Web type check, build, unit tests | PASS, 16 of 16 (rerun after the review fixes) | `checks-after-review.txt` |
| Production publish (`-c Release`) and smoke test | PASS: health and pages 200, API without sign-in 401 (rerun after the review fixes) | `checks-after-review.txt` |
| Browser checks in headless Chrome | PASS: 31, 6, 14 and 13 | `browser.txt` |
| Upgrade and rollback from the build before the Map | PASS, 11 of 11 | `upgrade.txt` |
| Performance at target size | PASS | `perf.txt`, `perf_ui.txt` |
| Real local model, as part of this round | NOT RUN | |
| Browsers other than Chrome, screen reader | NOT RUN | |
| Sustained load, pilot, CI | NOT RUN | |
| Independent review of this round | DONE once, by a second agent; its points are fixed here. Not reviewed again after the fixes | |
| Independent review of the animation | NOT RUN | |
| BLOCKED | none | |

Performance on the same seeded size as before: Map route p95 23 ms (354 KB), evidence with almost no records p95 128 ms, page to tree about 110 ms, expanding 500 rows 0.7 s.

### What the new tests do and do not catch

Protections were removed one at a time from copies of the code, and 207 confirmation, completion and graph tests were run against each (`scripts/mutations.py`, output in `verification/mutations.txt`). A theory with several cases counts as one test in the list of names; the counts below are all cases.

| Protection removed | Tests failed |
|---|---|
| Prerequisites are not re-checked at confirmation | 9, including the new race tests |
| Completion values are read leniently | 8, including the new parsing cases |
| Per-item lock | 3, including the new double-confirmation test |
| Graph write lock | 2: the existing `A_confirmation_waits_while_the_graph_is_being_changed` and a cycle test. **The new race tests do not fail** |

The race tests are timing-dependent in what they exercise, not in whether they pass: they now fail if the confirmation never wins or never loses in a sweep, and in four runs they did not. The added patterns in the frontend read-only test were not proved by a deliberate failure in this round; a reviewer added a WebSocket and a form to files under `web/src/map` and the test failed both times.

The write-method loop in the read-only API test is a backstop, because a read token's write is refused before routing. The route check above it, which now covers the four read routes the Map uses, is what would catch a new write method.

### To reproduce

```bash
dotnet build --no-incremental && dotnet test
(cd web && npm ci && npm run build && npm test)
```

The new tests are in `tests/Autonomix.Tests/NexoraVerificationApiTests.cs` and `DeveloperWorkflowTests.ConfirmationRaces.cs`. The browser scripts in `evidence-nexora-dim-01/scripts/` contain absolute paths from the session that ran them and need them changed elsewhere; they also need Node 24 and Chrome.

## The work as first delivered

| Item | Value |
|---|---|
| Worktree (since removed) | `/Volumes/External/Autonomix-map` |
| Branch (merged, since deleted) | `feature/nexora-map` |
| Starting commit | `4a4668220f3848e1679b6e0bf9cfa5a1950ab195` (`main`) |
| Final code commit | `5e1a22c00c0e5b19d3aee5381be17879002c9b43` |
| Code and test files changed | 38 (2,625 lines added, 93 removed) |

Things the Owner should know:

1. **Squash and rebase merges now stop dependent work.** They are recorded as Owner-attested, and only verified completions unlock. A task that depends on attested work stays locked, and its own work cannot be confirmed. The way on is for the Owner to remove the dependency, which is recorded as evidence. There is no way to turn an attested completion into a verified one.
2. **Rolling back is not safe after the first SubFeature node exists.** The previous build answers HTTP 500 for that project's graph (tested). No schema changes, so no automatic backup is made: copy the data folder before first use.

## Architecture decisions

| Decision | Choice and reason |
|---|---|
| Fifth level | `SubFeatureItem` is appended to the enum, and order comes from an explicit rank. Stored names and numeric values keep their meaning. |
| Completion record | The column keeps its name and type. It is read as raw text and interpreted by one function. Reading never rewrites it. |
| Completion without a commit | `Unresolved`, because it does not say what was merged. |
| Several completed work items on one task | The weakest one counts. |
| What unlocks | Done **and** every counted task verified. A parent is only as verified as its weakest task. |
| Confirmation | Prerequisites are checked again, in the graph and in git, while the graph's write lock is held. A refusal is recorded as `graph.confirm_refused`. |
| Blockers on the confirmed task itself | Do not refuse confirmation: it records what was merged. The task still shows Blocked and unlocks nothing. |
| Bad stored rows | Marked on their node. A node, dependency or blocker with an unreadable value is kept, so what it holds back stays held back; a work item that cannot be read is left out and named. That node and its ancestors are never done, and counts are reported as incomplete. |
| Unreadable work item status | No run that ends later, and no other write, replaces it. |
| Strict enum reading | Only the exact stored name is accepted. Anything else reads as the value that grants nothing. |
| Map reads | Three GET routes, each from one database snapshot. Status, counts and eligibility come from the same graph code the rest of the app uses. |
| Evidence attribution | By ids inside records and by stored links only, each labelled Chain, Table or Cited. |
| Frontend tests | Node's built-in test runner. No new packages. |

### Enum fields

Read strictly (14 of the 20 besides completion method): agent role, agent task kind, workspace kind, approval status, blocker status, category and severity, node type, dependency type, work item status, MCP server status, MCP tool risk, evidence kind, document review status.

Left as before, because none of them grants a permission: agent task status, MCP transport, document review phase, document source, question status, review step phase. Note that a stored `3` in agent task status still reads as `Succeeded`.

Evidence hashing is unchanged. A record whose stored kind is not an exact name now fails chain verification; before, `3` or `verified` passed unnoticed.

## Database and migration changes

None. No table, column or index was added, removed or altered, and there is no migration step. `NodeType` can now hold the text `SubFeatureItem`.

## Implemented capabilities

| Map capability | What it does |
|---|---|
| Product Tree Explorer | Five levels, name and status filters, keyboard navigation |
| Module and Feature Explorer | Modules, capabilities and features with progress |
| Server-derived status | Status, completion state and failed counts, all from the server |
| Dependency visualization | Layered drawing and a text list; unsatisfied links dashed |
| Impact analysis | Held up, cannot finish, and would unlock |
| WorkItem and agent links | Work items, agent runs, and marked links out to Developer and Evidence |
| Evidence provenance | Records with how each is tied, the chain check, and what cannot be resolved |

Core: five levels, subtree retrieval, strict completion parsing, verified-only unlock, confirmation-time validation, failed descendant counts.

## API changes

New, all GET, usable with a read-scope token:

- `/api/projects/{id}/map`
- `/api/nodes/{id}?take=&before=`
- `/api/nodes/{id}/evidence?includeChildren=&take=&before=`

Changed:

- `/api/projects/{id}/graph` adds `complete` on the response, `unlockEligible`, `failed`, `tasks` and `problems` on nodes, and `completion` on prerequisites.
- `completionMethod` on work items can now be `Unresolved`.
- Enum values can now be `Unrecognized` in responses, and are refused as input.
- `POST /api/work-items/{id}/confirm-merged` can now be refused because of prerequisites.

## Frontend changes

One new page, `NEXORA Map`, at `/nexora-map`, with one new menu item. The Dashboard and the app's name are unchanged. The page's code imports no request function but `get`, which a test enforces.

## Test results at first delivery (2026-12-16)

| Check | Result | Evidence |
|---|---|---|
| Backend baseline at the starting commit | PASS, 543 of 543 | `dotnet test tests/Autonomix.Tests` |
| Backend at the final code commit | PASS, 621 of 621, one full run | same command |
| Compiler warnings | 12, the same as the baseline | clean `--no-incremental` build |
| Web type check and production build | PASS | `npm run build` |
| Web unit tests | PASS, 15 of 15 | `npm test` |
| Upgrade and performance runs | run before the second review's fixes, not repeated | see those rows below |
| Upgrade of a database made by the old build | PASS, 11 of 11 | `evidence-nexora-dim-01/upgrade.txt` |
| Browser checks in headless Chrome, build of `8b1c684` | PASS, 31 of 31 and 13 of 13 | `evidence-nexora-dim-01/browser.txt`; the screenshots are from the earlier run |
| Performance at target size | PASS | `evidence-nexora-dim-01/performance.txt` |
| Runs with a real local model | NOT RUN | agent runs in tests use a fake provider |
| Browsers other than Chrome; screen reader | NOT RUN | |
| Concurrency under sustained load | NOT RUN | one deterministic lock test only |
| Pilot | NOT RUN | not authorized |

**One unexplained failure.** At an earlier commit (`87e0714`, 608 tests), 1 of 14 full runs had one failure, and the test's name was not captured. During the second review, a run of a deliberately broken copy took about 20 minutes and failed `Developer_fixes_bug_platform_verifies_reviewer_passes_and_the_Owner_decides`; its message was not captured, and it is not known whether the two are the same failure. Container tests have timed out intermittently before this work, but that is not shown to be the cause here.

Tests changed because the policy changed: two workflow tests expected an attested completion to unlock dependents, one test expected a single bad row to fail the whole graph, and some fixtures faked a completion by setting only the completion date. Each changed test says why.

## Security review

A second agent reviewed the diff without having written it. It found no critical or high defect and reported six points, all fixed:

1. The detail panel could stay stale after a status change.
2. One unreadable date on a work item failed the whole graph.
3. A work item with an unrecognized status could still be reviewed.
4. An evidence conflict showed from only one of the two nodes.
5. A damaged agent role widened what the agent could use (older than this branch).
6. An incomplete count could print as zero, and a linked deep node stayed hidden.

A further agent then re-checked those fixes. Five held. The third did not fully: the automatic pipeline could still overwrite an unrecognized status, which is now fixed. It also found that one bad value on a node, dependency or blocker row failed the whole graph, and that the Work tab said no work item had been linked when the only one could not be read. Both are fixed, and each new backend test fails when its fix is removed.

The detail panel reload, the Overview failed count, opening the tree to a linked node (items 1 and 6) and the new Work tab message have no test in the repository's test suites. A separate browser script (`ui2.mjs`) checks all four, and its checks fail when the fixes are removed. It is run by hand.

This was not a penetration test. The independent audit is still to be done.

- The new routes use the existing sign-in and read scope. Without a sign-in they answer 401.
- The map response leaves out descriptions, prompts, paths and test output. Node detail includes node and blocker descriptions, which the graph routes already exposed.
- A read token's use is logged as before, so a read does add an access record.

## Evidence integrity results

- A chain written by the old build verifies under the new one.
- Opening old data and reading the map changed no row.
- Editing a stored evidence kind fails verification.
- Records that disagree with the database are reported and attributed to neither node.

## Performance results

On seeded data (500 nodes, 600 dependencies, 50 blockers, 300 work items, 100,000 evidence records), on this Mac. p95 is the worst of the runs.

| Measure | Result | Target |
|---|---|---|
| Map route | 25 ms, 354 KB | 500 ms, 1 MB |
| Evidence, a node with almost no records (scans the whole log) | 158 ms | 500 ms |
| Evidence, a module with its children | 17 ms | 500 ms |
| Page load to visible tree | about 115 ms | 2 s |
| Expanding all 500 rows | 0.7 s | none set |

## Known limitations

- Changing a damaged node, dependency or blocker through the API still fails with HTTP 500; it has to be repaired in the database.
- Work item lists outside the graph, the blocker list's attached records and agent runs still fail on an unreadable value.
- An agent with a damaged role shows the wrong role on the Agents page and cannot be saved.
- The evidence route reads the log from newest to oldest, so its cost grows with the log. There is no index on the work item's node.
- The map route returns every node at once.
- Evidence written before a work item was linked may not appear.
- The evidence view reports missing and conflicting links. It has no separate "unknown target" category.

## Remaining risks

- The confirmation lock works within one process. Two instances on one data folder were not protected when this was written; ENH-010 on the M1 branch refuses a second instance.
- Creating, linking and starting work are still not serialized against graph changes (unchanged behaviour). Confirmation checks again.
- The hash chain makes edits detectable, not impossible, and it does not cover ordinary database columns. It did not detect removal of the newest records when this was written (finding B, closed on the M1 branch).

## Recommended next steps

1. ~~Review and merge draft pull request #27.~~ Done: merged.

Not rerun after the review fixes: the browser scripts, the upgrade, performance and tail scripts (they touch nothing the fixes changed).
2. Decide on finding B (where to anchor the end of the evidence log), and whether finding A is worth closing.
3. Send `main` and that pull request for independent audit.
4. Decide whether squash merges should have a verified path, since attested work blocks what depends on it.

## Evidence files

In [evidence-nexora-dim-01](evidence-nexora-dim-01/): the output of the upgrade, browser and performance runs, four screenshots of demo data, and the scripts. The scripts use absolute paths from the session that ran them and need them changed to run elsewhere. They use throwaway data folders only.
