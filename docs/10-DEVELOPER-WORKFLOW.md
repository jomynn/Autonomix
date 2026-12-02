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
| `Reviewing` | the Reviewer agent is inspecting the diff |
| `ReadyForOwner` | verification passed **and** review passed, both for the same diff |
| `NeedsWork` | the reviewer asked for changes or verification found a problem |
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

# 7. your decision
curl -s -H "$H" -H "$J" -d '{"accept":true,"note":"looks right"}' $U/work-items/<id>/owner-decision
```

Name the run profile in the prompt. A local model that is not told which profile to use will guess an id; the policy engine denies it, which wastes iterations.

If an agent needs approval for a write or a profile run, the task waits in `WaitingApproval`. Decide it through `/api/approvals` or the Approvals page.

To merge an accepted change, use git yourself from the repository: the work lives on the `autonomix/wi-…` branch's worktree, uncommitted, because agents do not commit in this MVP.

## What "verified" means

The platform runs the project's test profile on a snapshot of the worktree in a container, then checks that:

- there is a change, and every changed file is inside the write roots
- no change is hidden by `.gitignore`
- the tests actually ran: exit 0, no timeout, total above zero, nothing failed or skipped, totals parsed from real output ("no tests ran" is a failure)

The result (counts, changed files, image id, snapshot hash) is stored with the work item and in the evidence log as `Verified` or `Executed`.

`ReadyForOwner` requires verification and review to refer to the **same diff hash**. Any edit to the worktree afterwards invalidates both.

## Reviewer

A separate agent in a separate session with a **read-only** workspace on the same worktree. Tools: `list_files`, `read_file`, `search_files`, `get_diff`, `get_verification`, `submit_review`. It cannot write, run anything, decide approvals, or change its verdict once submitted. Its verdict is recorded as a `Claimed` statement and is advisory.

## Limits

- If you list the tests folder as a write root, the Developer can edit the tests. Use source folders only.
- Verification shows that tests pass, not that they are good.
- Developer and Reviewer use the same model family, so independence is of permissions and context, not of judgement.
- Python `unittest` is the only supported test output format.
- On a one-line bug, the local 7B model succeeded in 1 of 2 live attempts. Treat results as unproven on real engineering work.

More: [04-SECURITY-MODEL.md](04-SECURITY-MODEL.md), [05-DEFINITION-OF-DONE-REPORT.md](05-DEFINITION-OF-DONE-REPORT.md).
