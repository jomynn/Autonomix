# Architecture

Autonomix is a .NET 10 modular monolith: one ASP.NET Core host, one SQLite database, one React UI, SignalR for live events. Dependencies point one way.

```
web/ (React + Vite)
  └─ Autonomix.Api         REST, SignalR hub, security middleware, serves the built UI
       ├─ Autonomix.Developer   projects, git worktrees, work items, verification, reviewer tools
       └─ Autonomix.Platform
            ├─ Agents        runtime loop, agent CRUD, tool-name catalogue
            ├─ Tasks         queue, engine, budgets, task service
            ├─ Tools         registry, argument schemas, executor, file tools, run-profile tool
            ├─ Providers     Ollama adapter and loopback guard
            ├─ Policy        the only path to a tool
            ├─ Approvals     action-bound approvals
            ├─ Evidence      hash-chained log, redactor
            ├─ Execution     container runner, safe process, test-result parser
            ├─ Workspace     path guard, workspace service
            └─ Persistence   EF Core, SQLite
```

Developer depends on Platform, never the reverse. There is a single agent loop; Developer and Reviewer are agent profiles on that runtime with different grants.

## Trust rules the design is built around

- The model and everything it produces is **untrusted**. File contents may carry prompt injection.
- An agent cannot grant itself anything, edit its own configuration, or choose a command's arguments.
- A tool runs only with an `AuthorizedCall`, whose constructor is internal to the policy engine.
- "Verified" is something the platform computes by running tests itself, never something an agent reports.

Details and test references: [04-SECURITY-MODEL.md](04-SECURITY-MODEL.md).

## Task lifecycle

```
POST /api/tasks  or  POST /api/work-items/{id}/start
   → Queued → Running ⇄ WaitingApproval → Succeeded | Failed | Cancelled | TimedOut | Interrupted
```

1. The task enters a queue. The engine runs `Engine.Concurrency` tasks at once (MVP: 1).
2. The agent runtime builds the context and asks the model (Ollama, native tool calls).
3. Each requested tool call goes to the **policy engine**. If allowed, the executor runs it; if it needs approval, the task moves to `WaitingApproval` and its time limit is paused until the Owner decides.
4. Messages, tool-call counts and iterations are persisted. Every significant step writes an evidence record and publishes an event.
5. On restart, running tasks become `Interrupted` and the queue resumes.

Time and iteration budgets are enforced by the engine; `Engine.MaxToolOutputChars` and `Engine.MaxHistoryChars` bound what is sent back to the model.

## Policy order

Every tool call is checked in this order, and the first failure denies the call:

1. role ceiling (a Reviewer can never hold write or run tools)
2. the agent's grant for that tool
3. task kind (Chat, Developer, Review)
4. workspace read-only flag and write roots
5. path rules (relative only, no `..`, no `.git`, no secret-like names, no symbolic links)
6. run-profile grant and existence
7. approval requirement (tool in `ApprovalRequired`, or profile with `RequiresApproval`)

The path is re-checked immediately before use.

## Tools

| Group | Tools |
|---|---|
| Read | `list_files`, `read_file`, `search_files` (plus `get_diff`, `get_verification`) |
| Write | `write_file`, `replace_in_file` (inside write roots only) |
| Run | `run_profile` (an id from the Owner's configured profiles) |
| Review | `submit_review` (Reviewer role) |

`GET /api/tools` lists the authoritative catalogue.

## Command execution

Agent code runs only through a run profile, on a throw-away **copy** of the workspace, with: `--network none`, read-only root file system, all capabilities dropped, `no-new-privileges`, non-root user 65534, process/memory/CPU/fd limits, capped logs, fixed environment, no Docker socket, no host credentials. The copy has no `.git`, no symbolic links and no secret-like files. Timeout and cancellation kill the container.

## Evidence

Append-only records of kind `Claimed`, `Observed`, `Executed` or `Verified`, linked by hash. Agent statements are always `Claimed`; only the platform writes `Verified`. `GET /api/evidence/verify` re-walks the chain. It is tamper-evident, not tamper-proof.

## Events

SignalR hub at `/hub` pushes: `task`, `tool`, `delta`, `approval`, `evidence`, `workitem`. See [08-API-REFERENCE.md](08-API-REFERENCE.md).

## Data on disk

Everything lives under the data folder (default `./data`, git-ignored): the SQLite database, the Owner token file, workspaces, worktrees, run snapshots, and `api.log`. It is never mounted into a container.

**Schema version.** The database stores its schema version (SQLite `user_version`; a database without one is the legacy version 0). At start, before anything is created or changed and before the journal mode is touched, the version is read through SQLite (read-only, no pooling; never from the file's bytes, because after a kill it can still be only in the `-wal` file). A database from a newer build is refused with exit code 4 and a message, and its main file is not changed (SQLite may add an empty `-wal` and a `-shm` beside it). A new database is created from the model and stamped. An older one goes through numbered steps in `Persistence/SchemaVersion.cs`, oldest first, each preceded by a copy (`autonomix.db.before-upgrade-*`) and run in one transaction together with the new version, so a failed step changes nothing. Step 1 works from `Persistence/Schema/v1.json`, the schema the 1ad066d build wrote, and never from the current model, so a later step can add a column without step 1 adding it first. A database already at the current version is not repaired by guesswork. To change the schema: add a step with the next number, raise `SchemaVersion.Current`, and keep the model and the steps in agreement (a test compares an upgraded legacy database with a new one). Step 2 writes the evidence checkpoint baseline (`evidence.checkpoint` first, then the version); a new database gets its checkpoint at creation with id 0, and from version 2 on a missing file is reported as `missing`, never replaced. Builds older than this one have no guard and will still open a newer database; rolling back is only safe from a copy made before the upgrade.

**One instance per data folder.** At start, before it writes anything to the folder, the app takes an operating-system lock on `.autonomix.lock` there, and holds it until the process ends; the system releases it however the process ends, so a crash cannot leave it taken. A second instance on the same folder prints a message, exits with code 3 and changes nothing. It also refuses to start if the folder is on a file system that ignores locks (checked by opening the lock file a second time). This protects one machine and one local folder. It is not distributed locking and is not reliable on a network file system. `--healthcheck` does not use the lock. A build from before this one takes no lock: stop the old instance before starting a new one.

## Tests

`tests/Autonomix.Tests` covers the policy engine, path guard (42 adversarial cases), approvals, task engine, Ollama provider, evidence chain and redaction, container execution (real Docker), the developer workflow (real git), and the HTTP API. The author of the code also wrote the tests; see the limits in [05-DEFINITION-OF-DONE-REPORT.md](05-DEFINITION-OF-DONE-REPORT.md).
