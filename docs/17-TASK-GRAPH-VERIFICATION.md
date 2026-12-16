# Task graph (AR-TG-01): verification report

WP-07, 16 December 2026. For the Project Owner, to decide milestone M6.

## Result

All 14 acceptance criteria are met on branch `feature/task-graph-domain` at commit `9fc62f2`. The review found defects first; they are fixed. One design rule is not implemented (see [Not implemented](#not-implemented)).

Nothing has been pushed or merged. The branch merges cleanly into `main` at `1b166e5`: 22 files, 2758 lines added, 40 removed before this report.

## What was run

| Check | Result |
|---|---|
| Clean clone: build | 0 errors |
| Clean clone: full test suite | 538 passed, 0 failed, 0 skipped |
| Web type check and build | passed. `web/` is unchanged from `main`. Dependencies were copied from the main checkout because the offline package cache was incomplete. |
| Upgrade and both rollbacks, on copies of both local databases | passed (below) |
| Independent review of the whole branch | by a separate agent that wrote none of the code; its fixes re-checked by the same agent |

### Upgrade and rollback

Run on copies of `data/` (175 evidence records, 4 work items) and `data-demo/` (253, 5). Old build: `main` at `1b166e5`. The original files were unchanged afterwards (SHA-256).

| Step | Result on both copies |
|---|---|
| New build opens the database | 4 tables, 5 columns and 5 indexes added; existing rows intact; earlier backup equals the original; evidence chain verifies |
| Graph used over the API | nodes, dependency, blocker, gated work item and impact work; the blocked request is refused with 400 (the app logs such refusals at error level) |
| Rollback A: old build on the upgraded database | reads and writes work; the new build then opens it again with graph rows intact |
| Rollback B: restore the earlier backup, then old build | original counts and rows; evidence chain verifies |

## Acceptance criteria (design section 6)

| # | Criterion | Verdict | Main evidence |
|---|---|---|---|
| 1 | Module, Feature, Sub-feature and Task nodes, levels optional | Met | store tests; API probes |
| 2 | Adding nodes alters no existing node or evidence | Met | test compares nodes and evidence hashes |
| 3 | Dependencies added, removed, evaluated; cycles rejected | Met | tests including hierarchy and concurrent cycles |
| 4 | Gate holds for create and start by every route | Met | gate tests; API test for access tokens |
| 5 | Accept alone does not unlock; a confirmed merge does | Met | end-to-end test with real git and containers |
| 6 | Starting commit lacking a prerequisite is refused | Met | gate test |
| 7 | A blocked branch does not stop unrelated work | Met | blocker test |
| 8 | Blockers opened, evidenced, resolved, history kept | Met | store and API tests |
| 9 | Unlinked work items, tasks and schedules as before | Met, with the changes listed below | existing tests; no task or schedule code changed |
| 10 | Approval, permission and audit unchanged; graph writes need the Owner token | Met | API test: 403 on every write route for read and run tokens |
| 11 | Existing evidence readable, chain verifies | Met | upgrade and rollback run |
| 12 | All tests pass, none skipped | Met, with an intermittent failure (below) | 538/538 |
| 13 | Upgrade and both rollbacks verified on a copy | Met | upgrade and rollback run; the test suite itself covers upgrade only |
| 14 | No push or merge by platform or agents | Met | git is only read, plus `worktree add`; end-to-end test asserts `main` unchanged |

Changes to unlinked work items (criterion 9): an Owner rerun clears the earlier decision, an access token cannot rerun a decided item, and a completed item cannot be run again.

## Intermittent test failure

`ContainerIsolationTests.Timeout_stops_the_container` and `Cancellation_stops_the_container` sometimes find a container still listed. Seen in one full run here (timeout test), one full run by the reviewer (both) and one filtered rerun (timeout test). Later runs passed. The branch does not change the container code or these tests. The cause is not proven; a timing race, or containers from a test run in parallel, would both explain it.

## Defects found by this review and fixed

Commits `0a14445` and `9fc62f2`.

| Severity | Defect | Fix |
|---|---|---|
| High | Verifying after the worktree was removed erased the acceptance and stranded the item | the worktree is read before the decision is cleared |
| Medium | A rewritten base branch locked dependent tasks for good, including chained and pruned cases | a completion whose commit left the base branch can be confirmed again |
| Medium | A node update with omitted fields un-deferred the node; creates defaulted type, category and severity | omitted fields are kept; those three are required |
| Low-medium | A missing repository folder gave a 500 | refusal with the reason |
| Low-medium | With the audit off, a patch over 1,000,000 characters could be confirmed as verified when content had changed | never verified; name the commit |
| Low | Link and confirm could be saved without their evidence record | saved in one transaction |
| Low | The graph did not show that a completion was only attested | each node now reports `completion` |

## Review of the pull request, after M6

A code review of draft PR #23 found defects the checks above missed. Two mattered: a correct merge could be refused once git lengthened its abbreviated ids (criterion 5, refusing rather than passing), and a verification that could not run still erased the acceptance. Fixed, with four smaller ones: uncommitted files are named in the refusal, a hand-verified item can be linked, a restored decision is recorded, and a missing id is reported by name. 541 tests passed, none skipped, after these fixes. The clean-clone and database upgrade runs above are for `9fc62f2` and were not repeated; the database structure did not change.

Items verified or reviewed before this branch and not yet decided must be verified again, because the patch hash changed.

A re-check of those fixes found two more cases, both fixed: an automatic run that could not start verification left the item `Developing`, and overlapping runs of one item could undo each other. One run of a work item now starts or is verified at a time, which also stops two simultaneous start requests from launching two developer agents. 543 tests passed, none skipped.

Left for a separate change, older than this branch:

- a refused review request still deletes earlier reviews;
- a manual verify while a developer is running moves the item on, after which a second developer can be started in the same worktree (the two run at once only if `Engine.Concurrency` is above 1);
- a git or process error while starting a later reviewer leaves the item `Reviewing` until it is verified again.

## Not implemented

Design section 2 says node evidence is looked up through the node's work items and their tasks. No method or route does this. The evidence exists and is reachable per work item and task. Decide whether to add it as further work or drop the rule.

## Known limits

- A file your global git ignore hides, such as `.DS_Store`, is part of the change as the platform sees it; remove it before accepting.
- A merge resolved so as to drop the accepted change still confirms as verified.
- After a squash or rebase the content is taken on the Owner's word. If the rewrite also removed the item's starting commit, any commit in the base branch is accepted.
- If the base branch is rebased past a work item's starting commit before its first confirmation, reject the item and create a new one.
- A later revert is not detected.
- With the audit off, the hash recorded at accept can differ from the reviewed one. The freshness checks before accept compare at most the first 1,000,000 characters of a patch, as before this branch.
- Older behaviour, unchanged: in Development, a malformed request body returns 500; `GET /work-items/{id}/diff` returns 500 when the worktree is gone.
- There is no web UI for the graph (API only).
- `WorkItem.NodeId` has no index.
- Three work items accepted before this change have no recorded diff hash: accept them again, or confirm by naming the commit.
- Running this branch against live data upgrades the database on first start, after taking a backup.

## Open decisions and next steps

- OD-07 (no automatic starts) and OD-08 (API only) are still marked Pending in the design. The code follows the recommendation in both.
- M6 is independent review and Owner acceptance. Acceptance does not authorize a push, pull request or merge; each needs its own approval.
