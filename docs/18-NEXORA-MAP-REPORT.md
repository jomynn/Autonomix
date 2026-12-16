# NEXORA-DIM-01: final engineering report

Date: 2026-12-16. For the Project Owner and the independent auditor.

## Executive summary

The five-level hierarchy, the strict completion rules and the read-only NEXORA Map are implemented and tested. The branch is pushed as draft pull request #25. Nothing has been merged or deployed, and no operational data was read or changed.

| Item | Value |
|---|---|
| Worktree | `/Volumes/External/Autonomix-map` |
| Branch | `feature/nexora-map` |
| Starting commit | `4a4668220f3848e1679b6e0bf9cfa5a1950ab195` (`main`) |
| Final code commit | `5e1a22c00c0e5b19d3aee5381be17879002c9b43` |
| Code and test files changed | 38 (2,625 lines added, 93 removed) |

Three things the Owner should know before merging:

1. **Squash and rebase merges now stop dependent work.** They are recorded as Owner-attested, and only verified completions unlock. A task that depends on attested work stays locked, and its own work cannot be confirmed. The way on is for the Owner to remove the dependency, which is recorded as evidence. There is no way to turn an attested completion into a verified one.
2. **Rolling back is not safe after the first SubFeature node exists.** The previous build answers HTTP 500 for that project's graph (tested). No schema changes, so no automatic backup is made: copy the data folder before first use.
3. **The app running on port 5199 is still the old build.** It changes only when the branch is merged and the app is rebuilt and restarted.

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

## Test results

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

- The confirmation lock works within one process. Two instances on one data folder are not protected.
- Creating, linking and starting work are still not serialized against graph changes (unchanged behaviour). Confirmation checks again.
- The hash chain makes edits detectable, not impossible, and it does not cover ordinary database columns.

## Recommended next steps

1. Send the branch for independent audit.
2. Decide whether squash merges should have a verified path, since attested work now blocks what depends on it.
3. Copy the data folder, then merge and rebuild. Afterwards check `/api/evidence/verify`.
4. Before a pilot, run one real agent task through to a confirmed merge.

## Evidence files

In [evidence-nexora-dim-01](evidence-nexora-dim-01/): the output of the upgrade, browser and performance runs, four screenshots of demo data, and the scripts. The scripts use absolute paths from the session that ran them and need them changed to run elsewhere. They use throwaway data folders only.
