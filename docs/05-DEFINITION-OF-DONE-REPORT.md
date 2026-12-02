# Definition of Done: status against Spec §16

Date: 2026-12-02. Branch `work/wp6-container-developer` (not pushed, not merged).
Automated suite: **169 tests, all passing** (`dotnet test`; includes real git and real Docker tests).
Live validation: real `qwen2.5:7b` via Ollama, real Docker, disposable Python repository, through the HTTP API.
"Met" means implemented and verified in the way stated. Nothing is marked met on the strength of an agent's own statement.

| # | Criterion | Status | How it was verified |
|---|---|---|---|
| 1 | User creates or configures an agent | **Met** | API + UI form; validation tests (role ceilings, unknown tools/profiles, cloud models refused); default Assistant/Developer/Reviewer seeded. UI form not clicked in a browser. |
| 2 | Agent uses configured provider | **Met** | Ollama provider with native tool calls (`OllamaProviderTests`); live runs used `qwen2.5:7b`; cloud models refused. |
| 3 | User submits a task | **Met** | `POST /api/tasks` (sandbox chat) and work-item start; exercised live over HTTP. UI send box not clicked in a browser. |
| 4 | Task execution is tracked | **Met** | Task states, iterations, tool-call counts persisted; events over SignalR; `TaskEngineTests`. |
| 5 | Agent invokes authorized tools | **Met** | Live: list/search/read/replace/run_profile/write_file/get_diff/submit_review all ran through the policy engine. |
| 6 | Tool permissions are enforced | **Met** | `ToolPolicyTests` (15), role-ceiling tests; live: the model's first developer run asked for a profile it was not granted and was denied. |
| 7 | Workspace boundaries are enforced | **Met, with stated residual risk** | `PathGuardTests` (42 adversarial cases), write-root and read-only tests, snapshot tests. See security model §2 for the check-to-use window. |
| 8 | Execution can be observed | **Met (API/events); UI unverified** | Evidence log, task messages, SignalR events (`task`, `tool`, `delta`, `approval`, `evidence`, `workitem`). The UI pages compile and are served, but I did not view them in a browser. |
| 9 | Execution can be cancelled | **Met (engine/API); not run through the UI** | `Running_task_can_be_cancelled`, `Queued_task_can_be_cancelled_before_it_starts`, container `Cancellation_stops_the_container`. |
| 10 | Results are persisted | **Met** | SQLite; tasks, messages, work items, verification, reviews, approvals persisted; checked after a real restart. |
| 11 | Evidence and logs are accessible | **Met** | `/api/evidence`, chain verification (36 records intact after live run and restart), Evidence page. Tamper-evident, not tamper-proof. |
| 12 | Developer Agent performs a bounded approved engineering workflow | **Met on a disposable repository** | `DeveloperWorkflowTests` (16 cases) and a live run: worktree + branch, real model fixed the bug (one line, in the write root only), platform ran tests in a container, base branch unchanged, nothing committed. Live success rate is 1 of 2 attempts; the first failure was a prompt defect that is now fixed. Not run on any valuable repository (by decision Q10). |
| 13 | Reviewer reviews independently within enforced permissions | **Met, with the stated limit** | Reviewer tests (cannot write/run/approve/resubmit); live review passed the correct fix. Same model family, so independence is of permissions, not of judgement. |
| 14 | Validation results are recorded | **Met** | Verification report (counts, changed files, hidden/out-of-scope files, image id, snapshot hash) stored with the work item and in evidence as `Verified`/`Executed`. |
| 15 | Application restarts without losing required state | **Met** | `Restart_interrupts_running_tasks_and_resumes_the_queue`; live: restarted the API, work item still `ReadyForOwner` with verification and review intact, chain still valid, Owner decision then recorded. |

## Authorized order of work (Owner decision, 2026-11-30)
1. Secure LADCP backup: done (`/Volumes/External/Backups/LADCP-20261130/`, encrypted, checksum + restore notes). LADCP untouched.
2. Repository and project foundation: done. 3. Architecture implementation: done. 4. Ollama tool-call validation: done (`docs/03`, spike results).
5. Controlled container execution: done. 6. Developer workflow in a disposable repository: done. 7. Reviewer validation: done.
8. Tests, evidence, security review: done as described in `docs/04-SECURITY-MODEL.md` (self-review only).

## Defects found by running it for real (all fixed, each with a test or live re-run)
- A fast task could finish before its id/status were recorded, so its result was lost (found by an intermittent test failure).
- The database model was cached per process, so a second host in the same process lost the Developer tables.
- A write root of `/etc` was silently turned into `etc`.
- Docker tests saw each other's containers when run in parallel.
- The real model guessed a run-profile id because the task never named it.
- Listing the root of a workspace in the Owner view returned 403.

## Honest limits
- Self-reviewed. No independent security review.
- UI not exercised in a browser.
- Image pinning is available but off in default configuration.
- Approving a work item records the decision; merging is the Owner's manual git action. Agents do not commit in this MVP.
- One local model, one task at a time, a Python test runner only.

## Scope boundaries respected
No push, no merge, no branch deletion, no force operations; no valuable repository used as a target; LADCP not run or modified; no cloud model used.
