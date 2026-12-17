# Developer workflow

A work item takes a task description to a verified, reviewed change that waits for the Owner. **The platform never commits, pushes, merges, resets or deletes a branch.** Accepting a work item records your decision; you merge in git yourself.

## Prerequisites

- A repository strictly inside an `AllowedRepositoryRoots` folder, with a clean git top-level (see [09-CONFIGURATION.md](09-CONFIGURATION.md)). Use `scripts/make-disposable-repo.sh` for a safe first run.
- A run profile that runs the project's tests (default: `python-unittest`).
- Ollama and Docker running.

## States

```
Created → Developing → Verifying → Reviewing → ReadyForOwner
                          │            │
                          └────────────┴──→ NeedsWork | Failed
```

| State | Meaning |
|---|---|
| `Created` | work item exists, nothing has run |
| `Developing` | the Developer agent is editing the worktree |
| `Verifying` | the platform is running the verify profile |
| `Reviewing` | a Reviewer agent is inspecting the diff (with a team, one reviewer after another) |
| `ReadyForOwner` | verification passed **and** every review passed, all for the same diff |
| `NeedsWork` | a reviewer asked for changes, verification found a problem, or the worktree changed after verification or review |
| `Failed` | the run could not complete |

## Step by step

```sh
TOKEN=$(cat data/owner-token); H="Authorization: Bearer $TOKEN"; U=http://127.0.0.1:5199/api; J='Content-Type: application/json'

# 1. register the repository
curl -s -H "$H" -H "$J" -d '{"name":"calc-demo","repoPath":"/abs/path/data/repos/calc-demo","baseRef":"main","verifyProfile":"python-unittest"}' $U/projects

# 2. create the work item. writeRoots limits where the Developer may write.
curl -s -H "$H" -H "$J" -d '{"projectId":"<project-id>","title":"Fix add()","prompt":"add() returns the wrong result; make tests pass. Run the python-unittest profile to check.","writeRoots":["src"]}' $U/work-items

# 3. Developer works in a new worktree on branch autonomix/wi-…
curl -s -X POST -H "$H" $U/work-items/<id>/start

# 4. inspect the change
curl -s -H "$H" $U/work-items/<id>/diff

# 5. the platform runs the tests itself
curl -s -X POST -H "$H" $U/work-items/<id>/verify

# 6. an independent, read-only Reviewer inspects the diff
curl -s -X POST -H "$H" $U/work-items/<id>/review

# 7. the local pre-merge audit of the current diff (accepting needs it to pass; see 15-PRE-MERGE-AUDIT.md)
curl -s -X POST -H "$H" $U/work-items/<id>/audit

# 8. your decision
curl -s -H "$H" -H "$J" -d '{"accept":true,"note":"looks right"}' $U/work-items/<id>/owner-decision
```

Name the run profile in the prompt. A local model that is not told which profile to use will guess an id; the policy engine denies it, which wastes iterations.

If an agent needs approval for a write or a profile run, the task waits in `WaitingApproval`. Decide it through `/api/approvals` or the Approvals page.

To merge an accepted change, use git yourself from the repository: the work lives on the `autonomix/wi-…` branch's worktree, uncommitted, because agents do not commit in this MVP.

## Work items and the task graph

A work item may belong to a task of the project's [task graph](08-API-REFERENCE.md#task-graph). Work items that do not are unaffected by the graph.

A linked work item can be created, linked or started only while its task is not deferred, blocked or done, every prerequisite is done, and the task has no other open work item. At start, its starting commit must also contain each prerequisite's merged change; if it does not, reject it and create a new one. Refusals are recorded in the evidence log. Rejecting a linked work item closes it.

A new developer run, verification or review that you ask for clears your earlier accept or reject, because it no longer refers to what will be there. The evidence log keeps it. An access token cannot run a work item you have accepted or rejected.

## Confirming a merge

Accepting does not finish a task. A task is done, and unlocks what depends on it, when its accepted change is in the base branch:

1. Commit in the work item's worktree, on its `autonomix/wi-…` branch.
2. Merge that branch into the base branch.
3. `POST /work-items/{id}/confirm-merged` with `{}`.

The platform only reads git. It checks that the worktree is clean (a refusal names the files; your global git ignore file does not apply, so remove strays such as `.DS_Store`), that something was committed, that the committed change is exactly the one you accepted, and that the base branch contains that commit. It does not check what the merge did with it: a merge resolved so as to drop the change (or `merge -s ours`) still counts.

After a squash merge or a rebase, send `{ "commit": "<id in the base branch>" }` instead. The platform then checks only that the commit is in the base branch and comes after the work item's starting commit (so if the base branch was itself rebased past that commit, reject the item and create a new one); **the content is taken on your word** and recorded as `OwnerAttested`. A later revert is not detected. An attested completion unlocks nothing in the task graph: what depends on it stays locked until the Owner removes that dependency.

If the base branch is later rewritten and no longer holds the confirmed commit (for example a local merge replaced by a squash merge), dependent tasks refuse to start; call `confirm-merged` again with the commit that now holds the change. If the rewrite also removed the item's starting commit, the platform can then check only that the named commit is in the base branch.

A change whose patch is over 1,000,000 characters cannot be checked by the platform: name the commit.

A work item accepted before the platform recorded what was accepted cannot be checked: accept it again, or name the commit.

## What "verified" means

The platform runs the project's test profile on a snapshot of the worktree in a container, then checks that:

- there is a change, and every changed file is inside the write roots
- no change is hidden by `.gitignore`
- the tests actually ran: exit 0, no timeout, total above zero, nothing failed or skipped, totals parsed from real output ("no tests ran" is a failure)

The result (counts, changed files, image id, snapshot hash) is stored with the work item and in the evidence log as `Verified` or `Executed`.

`ReadyForOwner` requires verification and every review to refer to the **same diff hash**. Any edit to the worktree afterwards invalidates them. Running verification again, or starting the Developer again, discards the reviews already recorded.

## Reviewer

A separate agent in a separate session with a **read-only** workspace on the same worktree. Tools: `list_files`, `read_file`, `search_files`, `get_diff`, `get_verification`, `submit_review`. It cannot write, run anything, decide approvals, or change its verdict once submitted. Its verdict is recorded as a `Claimed` statement and is advisory.

## Teams

A team saves a line-up so you do not pick agents each time: one Developer agent and 1 to 3 ordered Reviewer agents. The shape of the pipeline is fixed and a team cannot change it: **Develop, then platform Verify (always), then each reviewer in order, then the Owner (always last).**

```sh
# create a team from existing agents (see GET /api/agents for ids)
curl -s -H "$H" -H "$J" -d '{"name":"Careful team","developerAgentId":"<dev-id>","reviewerAgentIds":["<rev1-id>","<rev2-id>"]}' $U/teams

# create a work item from the team instead of naming agents
curl -s -H "$H" -H "$J" -d '{"projectId":"<project-id>","title":"Fix add()","prompt":"…","writeRoots":["src"],"teamId":"<team-id>"}' $U/work-items
```

How a team behaves:

- `teamId` and `developerAgentId` / `reviewerAgentId` are mutually exclusive. Pick one way.
- The team's members are **copied** into the work item when it is created. Editing or deleting the team later does not change a work item already made from it.
- `POST /work-items/{id}/review` starts the first reviewer. When a reviewer passes, the next one starts automatically; you do not call review again.
- Reviewers do not see each other's opinions. Each is told only its position (for example "reviewer 2 of 3").
- The chain stops at the first reviewer that does not pass, and the work item becomes `NeedsWork`. It becomes `ReadyForOwner` only when verification and **all** reviewers passed on the current diff.
- If a later reviewer in the chain has been deleted or no longer has the Reviewer role, the item moves to `NeedsWork` with a note saying the next review could not start.

Using several reviewers adds more opinions, not more independence: if they run on the same model they can share blind spots. Choose reviewers on different models if you have them.

## Limits

- If you list the tests folder as a write root, the Developer can edit the tests. Use source folders only.
- Verification shows that tests pass, not that they are good.
- Developer and Reviewer use the same model family, so independence is of permissions and context, not of judgement.
- Python `unittest` is the only supported test output format.
- On a one-line bug, the local 7B model succeeded in 1 of 2 live attempts. Treat results as unproven on real engineering work.

More: [04-SECURITY-MODEL.md](04-SECURITY-MODEL.md), [05-DEFINITION-OF-DONE-REPORT.md](05-DEFINITION-OF-DONE-REPORT.md).

## Registering a repository from a source (disposable clone)

Use **Settings → Register a project from a source repository** (or `POST /api/settings/projects/register`). `POST /api/projects` still registers a repository that already lies inside an allowed root.

Lifecycle: (1) the source repository is validated (real Git top folder, safe configuration, not a symbolic link, outside every allowed root); (2) the workspace root must be inside an allowed root *in force now*; (3) branch and baseline commit are captured (uncommitted source changes are reported and not copied); (4) a clone is made at `<workspace root>/<project name>`: objects copied (no hard links, no alternates), hooks not copied, remote removed, checked out at the baseline; an existing folder is never overwritten (use *existing clone* to verify and reuse an isolated one at the baseline); (5) the clone is verified (inside a root, distinct from the source, at the baseline, no remote, no shared objects) and the source is shown unchanged; (6) the clone is registered through the normal project path. Work items then make worktrees from the clone as before. If a step fails after the clone was made by this call, that clone (and only it) is removed.

**ThaiLabHub.LIMS.** Source `/Volumes/External/Workspace/ThaiLabHub.LIMS`, workspace root `/Volumes/External/Autonomix/data/repos`, strategy Disposable Clone, mode Controlled Development. This was not run against the real repository (not authorised); it was run against a disposable stand-in.
