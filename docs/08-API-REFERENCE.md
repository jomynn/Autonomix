# API reference

Base URL: `http://127.0.0.1:5199` (loopback only). All paths below are under `/api` unless noted. Bodies and responses are JSON.

## Authentication and request rules

| Rule | Detail |
|---|---|
| Owner token | Every `/api` and `/hub` call except `GET /api/health` needs `Authorization: Bearer <token>`. The token is in `<data>/owner-token`. |
| SignalR | The browser WebSocket cannot set headers, so `/hub` also accepts `?access_token=<token>`. REST rejects a token in the query string. |
| Host | Must be `127.0.0.1`, `localhost` or `[::1]`, otherwise `421`. |
| Origin | If present it must be this app or the local dev server over `http`, otherwise `403`. |
| Missing or wrong token | `401 {"error":"owner token required"}` |
| Access token | `Authorization: Bearer amx_pat_…` is accepted in place of the Owner token only for the routes its scopes cover (below). Otherwise `403`. Unknown, expired or revoked: `401`. |

```sh
TOKEN=$(cat data/owner-token)
curl -s -H "Authorization: Bearer $TOKEN" http://127.0.0.1:5199/api/status
```

## Access tokens and provider keys (Owner token only)

| Call | Does |
|---|---|
| `GET /api/access-tokens` | `{ scopes, maxActive, maxDays, tokens[] }`. Each token: id, name, prefix, scopes, created/expires/last used/revoked, status, `revocationRecordMissing` (revoked, but its evidence record could not be written; revoke again to write it). Never the secret or its hash. |
| `POST /api/access-tokens` | `{ name, scopes[], expiresInDays }` (1 to 90 days, at most 10 active). Returns `{ token, secret }`. The secret is returned only here. |
| `DELETE /api/access-tokens/{id}` | Revoke. Takes effect on the next request. |
| `GET /api/access-tokens/activity?take=` | Newest first, up to 500: evidence records of access-token use (`access_token.*`), MCP gateway calls and changes (`mcp_gateway.*`) and pre-merge audits (`audit_*`). |
| `GET /api/provider-keys` | `{ keys[], problem }`. `keys` lists providers that are cloud or name an `ApiKeyEnv`: `source` is `environment`, `stored` or `none`, plus a 4-character hint. Never the key. `problem` is null, or `{ message, code }` when the key files cannot be used; the providers are listed either way. Codes are below. |
| `PUT /api/provider-keys/{name}` | `{ key }` stores it encrypted. |
| `DELETE /api/provider-keys/{name}` | Removes the stored key. |
| `POST /api/provider-keys/reset` | Moves `provider-keys.json` and `secrets.key` aside as dated backups in the data folder (`*.reset-<time>`, never deleted) and starts with no stored keys. Leftover `*.tmp` files are moved too. All or nothing: if one move fails, the others are put back. Returns `{ backups[] }`. A failed reset is a 400 saying whether anything was left moved. |

The key-file problem codes, in `problem.code` and in 400 errors from these routes:

| Code | When | What to do |
|---|---|---|
| `provider_keys_damaged` | `provider-keys.json` is not valid or is a folder; `secrets.key` has the wrong length or is a folder | Reset |
| `provider_keys_secret_missing` | `secrets.key` is missing while usable keys are stored | Restore `secrets.key` from a backup; reset if you cannot |
| none | Anything else, for example a file that cannot be read (permissions, a disk error) | Fix the cause; do not reset, the files may be healthy |

A missing `provider-keys.json` is not a problem: it means no keys are stored.

A stored key is always used for its provider: if it cannot be read, calls to that provider stop with the reason rather than going out without it. Remove the stored key to call the provider without one.

Access token scopes:

| Scope | Routes |
|---|---|
| `read` | Every `GET`/`HEAD` under `/api` (except the two groups above, the Owner-only groups and the three `audit:read` routes) and `/hub` |
| `tasks:create` | `POST /api/tasks`, `POST /api/tasks/{id}/cancel`, `POST /api/work-items` |
| `work-items:run` | `POST /api/work-items/{id}/start`, `/verify`, `/review`, `/audit` |
| `audit:read` | `GET /api/audits`, `GET /api/audits/{workItemId}` and `GET /api/nodes/{id}/export` only: `403` on everything else, `/hub` and `/mcp` included. A token with this scope cannot have another one (`400`). |
| `mcp:invoke` | `/mcp` only (the MCP gateway). Nothing under `/api`. |
| none | Everything else: approvals, Owner decisions, agents, teams, projects, schedules, settings, model checks, token and key management |

```sh
curl -s -H "Authorization: Bearer amx_pat_…" http://127.0.0.1:5199/api/work-items
```

## Status and settings

| Method and path | Purpose |
|---|---|
| `GET /health` | `{ "ok": true }`. No token needed. |
| `GET /status` | Ollama status, Docker availability, evidence-chain check, run-profile ids |
| `GET /monitor` | Team monitor snapshot: per-agent state, provider, queue, waiting approvals, 24 h counts; work items with verification and reviewer-chain progress. Names, statuses and counts only (no prompts or output). The UI also refreshes it on hub events. |
| `GET /providers/detect` | Finds LM Studio, llama.cpp and vLLM on their default loopback ports. Detection only. |
| `GET/POST /schedules`, `PUT/DELETE /schedules/{id}`, `POST /schedules/{id}/run` | Owner-defined recurring prompts for General agents (interval 5 min to 30 days, at most 20). Each runs in its own sandbox with no write access and is skipped while its previous task is unfinished. |
| `GET /settings` | Effective configuration, read-only (`editable: false`). Never includes the token. |

## Agents and tools

| Method and path | Body | Purpose |
|---|---|---|
| `GET /agents` | | list agents (Assistant, Developer and Reviewer are seeded) |
| `POST /agents` | `AgentDto` | create an agent |
| `PUT /agents/{id}` | `AgentDto` | update an agent |
| `GET /tools` | | tool catalogue with kinds |

`AgentDto`:

```json
{
  "name": "My Developer",
  "role": "Developer",                 // General | Developer | Reviewer
  "model": "qwen2.5:7b",
  "instructions": "…",
  "grants": {
    "tools": ["list_files","read_file","search_files","replace_in_file","run_profile"],
    "runProfiles": ["python-unittest"],
    "approvalRequired": ["write_file"]
  },
  "maxIterations": 12, "maxToolCalls": 40, "maxDurationSeconds": 600, "toolTimeoutSeconds": 60
}
```

Saving is refused when a tool is unknown, a run profile does not exist, the role ceiling is exceeded (a Reviewer cannot hold write or run tools), or the model is a cloud model.

## Agent wiki

Off unless `Wiki.Enabled` is true; while off, `/api/agents/{id}/wiki` and every `/api/wiki/*` route answer 400. Routes: [13-AGENT-WIKI.md](13-AGENT-WIKI.md#api). The wiki tools appear in `GET /api/tools` only while it is on.

## MCP servers

Off unless `Mcp.Enabled` is true; while off, every `/api/mcp/*` route answers 400. Routes, the probe and approve flow, and per-tool settings: [12-MCP.md](12-MCP.md#api). Approved MCP tools also appear in `GET /api/tools` with kind `External`.

## MCP gateway

Owner token for changes. Clients call `POST /mcp` with an `mcp:invoke` access token; the Owner token is refused there. Full guide: [14-MCP-GATEWAY.md](14-MCP-GATEWAY.md).

| Call | Does |
|---|---|
| `GET /api/mcp-gateway` | `{ enabled, endpoint, limits, tools[] }`. Each tool has its MCP `definition` as clients see it. |
| `POST /api/mcp-gateway/tools` | `{ toolName, description, agentId, enabled?, maxInputChars? }`. Refused while the gateway is off, for a non-local agent model, or for a duplicate name. |
| `PUT /api/mcp-gateway/tools/{id}` | Same body. |
| `DELETE /api/mcp-gateway/tools/{id}` | Unpublish (works while the gateway is off). |
| `POST /api/mcp-gateway/tools/{toolName}/test` | `{ message }` → `{ ok, text }`. The same call a client makes, recorded with caller `owner`. |
| `POST /mcp` | JSON-RPC 2.0: `initialize`, `ping`, `tools/list`, `tools/call` with `{ name, arguments: { message } }`. `404` while off, `429` over the rate limit. |

## Teams

A team is a saved line-up: one Developer-role agent and 1 to 3 ordered Reviewer-role agents. See [10-DEVELOPER-WORKFLOW.md](10-DEVELOPER-WORKFLOW.md#teams).

| Method and path | Body | Purpose |
|---|---|---|
| `GET /teams` | | list teams, by name |
| `POST /teams` | `TeamDto` | create a team |
| `PUT /teams/{id}` | `TeamDto` | replace a team's name, description and members; `404` if unknown |
| `DELETE /teams/{id}` | | delete the saved line-up, returns `{ "deleted": true }`; `404` if unknown |

`TeamDto`:

```json
{
  "name": "Careful team",              // 1-60 characters, unique
  "description": "optional",            // up to 500 characters
  "developerAgentId": "<agent-id>",     // must have the Developer role
  "reviewerAgentIds": ["<id1>", "<id2>"] // 1-3 distinct agents, each with the Reviewer role, in review order
}
```

A team view contains `id`, `name`, `description`, `developerAgentId`, `reviewerAgentIds` and `createdAt`. Saving is refused for a wrong role, an unknown agent, a duplicate reviewer, zero or more than three reviewers, or a name already in use. Creating, updating and deleting a team each write an `Observed` evidence record. Deleting a team does not affect work items already created from it.

## Workspaces and files

| Method and path | Purpose |
|---|---|
| `GET /workspaces` | list workspaces |
| `POST /workspaces` | create a sandbox. Body `{ "name": "scratch" }` |
| `GET /workspaces/{id}/files?path=` | list a folder (empty path is the root) |
| `GET /workspaces/{id}/file?path=` | read one file |

Paths are relative and pass the same path guard as agent tools.

## Tasks and sessions

| Method and path | Purpose |
|---|---|
| `POST /tasks` | start a chat task. Body `{ "agentId", "workspaceId", "prompt", "sessionId"?, "writeRoots"? }` |
| `GET /tasks?status=&sessionId=&take=` | list tasks |
| `GET /tasks/{id}` | one task, `404` if unknown |
| `POST /tasks/{id}/cancel` | `{ "cancelled": true|false }` |
| `GET /sessions?agentId=` | recent sessions |
| `GET /sessions/{id}/messages` | messages of a session |

Task `status`: `Queued`, `Running`, `WaitingApproval`, `Succeeded`, `Failed`, `Cancelled`, `TimedOut`, `Interrupted`.

## Approvals

| Method and path | Purpose |
|---|---|
| `GET /approvals?status=` | list (`Pending`, `Approved`, `Rejected`, `Consumed`, `Expired`) |
| `POST /approvals/{id}/decide` | body `{ "approve": true }`. Single use; a second decision is refused. |

An approval is bound to a SHA-256 over task, workspace, tool and canonical arguments. Only this endpoint can decide one.

## Evidence

| Method and path | Purpose |
|---|---|
| `GET /evidence?taskId=&take=&before=` | records, newest first, paged with `before` |
| `GET /evidence/verify` | re-walks the hash chain and compares its end with the checkpoint. Read-only. Returns `ok`, `records`, `firstBadId`, `reason`, `problems` (every gap or bad link, the walk does not stop at the first), `laterRecordsConsistent`, and `checkpoint` (`status`: `ok`, `baseline`, `writeFailed`, `none`, `failed`, `missing`, `unreadable`; plus a message). `ok` is false for `failed`, `missing` and `unreadable`. `/status` carries the same result under `evidenceChain`. There is no route that returns or changes the checkpoint; use the command line below. |

Command line, run against the data folder while the app runs or stopped (read-only, no lock, schema version 2 or newer, creates nothing but the export): `Autonomix.Api --export-checkpoint <file>` writes the checkpoint after verifying, and refuses while a failure is latched or if the file exists. `Autonomix.Api --verify-checkpoint <file>` checks the log against an export (exit 0 matches, 1 does not, 2 bad input or any database error, reported as one short line).

Record kinds: `Claimed`, `Observed`, `Executed`, `Verified`.

## Backup (Owner token only)

| Method and path | Does |
|---|---|
| `POST /backup` | Makes a backup and answers when it is complete: `{ backup, warning }`. `warning` is set if the backup does not pass its check (the source was already damaged) or its evidence record could not be written. `409` with the reason if none was made, or while one is running. |
| `GET /backup` | `{ folder, everyHours, running, backups[], unfinished[], lastScheduledError, disk }`, newest first, from the manifests. `disk`: whether the folder is on the disk of the data, `same`, `different` or `unknown`; only `different` means another disk. |

An access token gets `403` for both. No route restores, downloads or deletes a backup. Command line: `--check-backup <folder>`. See [Backup and restore](09-CONFIGURATION.md#backup-and-restore).

## Audits

All read only. The Owner token or an `audit:read` token; a `read` token gets `403`. Prompts, diffs and worktree paths are not returned, and paths or credentials in the rest are masked.

| Method and path | Returns |
|---|---|
| `GET /audits?take=&skip=` | `{ total, audits[] }`, the last changed work item first, up to 200. Each is the newest audit of one work item: `workItemId`, `title`, `projectId`, `projectName`, `nodeId`, `diffSha`, `passed`, `model`, `provider`, `requestedBy`, `at`, `ownerDecision`, `unreadable`, `checks[]`. |
| `GET /audits/{workItemId}` | the same, plus `history[]`: every audit of the work item from its evidence records (`evidenceId`, `at`, `passed`, `diffSha`, `model`, `provider`, `requestedBy`, `hash`). `404` if it has none. |

`requestedBy` is `owner` or `access-token <id> <name>`. It is null for an audit from before this was recorded: "not recorded", not a guess. `provider` is null in the same way, and `none` when no model answered; `model` is then the one that was asked. `unreadable` means the stored audit cannot be read; `passed` is then null.

## Projects and work items

| Method and path | Body | Purpose |
|---|---|---|
| `GET /projects` | | list projects |
| `POST /projects` | `{ "name", "repoPath", "baseRef", "verifyProfile" }` | register a repository (must be strictly inside an allowed root) |
| `GET /work-items?projectId=` | | list work items |
| `POST /work-items` | `{ "projectId", "title", "prompt", "writeRoots", "developerAgentId"?, "reviewerAgentId"?, "teamId"?, "nodeId"? }` | create a work item. `teamId` cannot be combined with `developerAgentId` or `reviewerAgentId` (`400`). `nodeId` places it on a task of the [task graph](#task-graph) and needs the Owner token (`403` otherwise). |
| `GET /work-items/{id}` | | one work item |
| `GET /work-items/{id}/diff` | | current diff of the worktree |
| `POST /work-items/{id}/start` | | run the Developer agent in a new worktree and branch |
| `POST /work-items/{id}/verify` | | platform runs the verify profile on a snapshot |
| `POST /work-items/{id}/review` | | start a fresh review round with the first reviewer; earlier reviews are discarded. Later reviewers in a team start automatically. |
| `POST /work-items/{id}/audit` | | run the local pre-merge audit on the current diff (only when ready for the Owner). Returns the report; see [15-PRE-MERGE-AUDIT.md](15-PRE-MERGE-AUDIT.md). |
| `POST /work-items/{id}/owner-decision` | `{ "accept": true, "note"? }` | record the Owner's decision. Accepting needs a passed audit of the current diff while `Audit.Required` is on (`400` otherwise). |

| `PUT /work-items/{id}/node` | `{ "nodeId" }` | link an existing work item that is not running to a task (Owner token) |
| `POST /work-items/{id}/confirm-merged` | `{ "commit"? }` | record that an accepted change is in the base branch (Owner token). See [confirming a merge](10-DEVELOPER-WORKFLOW.md#confirming-a-merge). |

States and meaning: [10-DEVELOPER-WORKFLOW.md](10-DEVELOPER-WORKFLOW.md).

## Task graph

A project can be broken into modules, capabilities, features, sub-features and tasks (stored as `Module`, `Feature`, `SubFeature`, `SubFeatureItem`, `Task`), with finish-to-start dependencies and blockers. Reading needs the Owner token or a `read` access token; **every change needs the Owner token**. Agents have no tool that reads or edits the graph. A refused request is `400` with the reason. A body that is not valid JSON, or has an unknown enum value, is rejected before it reaches the graph, as on other routes.

| Method and path | Body | Purpose |
|---|---|---|
| `GET /projects/{id}/graph` | | every node with its status, what it waits for, its open blockers, why it cannot start, and for a finished task how its merge was confirmed (`completion`: `OwnerAttested` was not checked by the platform); and the dependency links |
| `POST /projects/{id}/nodes` | `{ "nodeType", "name", "description"?, "parentNodeId"?, "priority"? }` | add a node. `nodeType`: `Module`, `Feature`, `SubFeature`, `SubFeatureItem`, `Task`. A child must be of a lower type; a task has no children. Nodes are never deleted or moved. |
| `PUT /nodes/{id}` | `{ "name"?, "description"?, "priority"?, "deferred"? }` | rename, describe, prioritise, defer. What is left out stays as it is. |
| `GET /nodes/{id}/impact` | | what is held up if this node is blocked (`direct`, `downstream`, `cannotFinish`), and what completing it would unlock (`wouldUnlock`) |
| `POST /dependencies` | `{ "predecessorNodeId", "successorNodeId" }` | the successor waits until the predecessor is done **and verified**: an `OwnerAttested` or `Unresolved` completion unlocks nothing. `confirm-merged` checks this again. Cycles are refused. |
| `DELETE /dependencies/{id}` | | remove a link |
| `GET /projects/{id}/blockers?nodeId=&status=` | | blockers, open and resolved; with `nodeId`, those that apply to that node |
| `POST /nodes/{id}/blockers` | `{ "category", "severity", "description", "resolutionCriteria" }` | open a blocker. `category`: `MissingRequirement`, `DependencyMissing`, `RequirementConflict`, `TechnicalConstraint`, `VerificationFailure`. `severity`: `Low`, `Medium`, `High`, `Critical` (information only: any open blocker blocks). |
| `POST /blockers/{id}/resolve` | `{ "note", "evidenceIds"? }` | resolve, saying how the criteria were met |
| `POST /blockers/{id}/evidence` | `{ "evidenceId" }` | attach an evidence record |
| `GET /projects/{id}/map` | | the NEXORA Map: every node with status, completion state, task counts (with whether they are complete) and dependencies |
| `GET /nodes/{id}?take=&before=` | | one node: description, blockers here and above, work items with their agent runs (each with `models[]`: the provider and model that answered, from the evidence; `askedModel`; and `modelRecorded`, false for runs from before this was stored), and `unreadableWorkItems` (ids of linked items whose stored data cannot be read) |
| `GET /nodes/{id}/evidence?includeChildren=&take=&before=` | | records tied to the node by ids and stored links, each with how it is tied (`Chain`, `Table`, `Cited`) |
| `GET /nodes/{id}/export` | | the audit bundle of the node and everything under it: one file that `--verify-bundle` checks offline. `409` with the reason if it cannot be made. Not for a `read` token. See [23-AUDIT-BUNDLE.md](23-AUDIT-BUNDLE.md). |

Node status: `Deferred`, `Blocked`, `Done`, `InProgress`, `Verifying`, `AwaitingOwner`, `AwaitingMerge`, `Failed`, `Locked` (a prerequisite is not done and verified), `Available`, `Planned` (a parent with nothing to start).

## Kickoff document review (Owner token only)

| Method and path | Body | Purpose |
|---|---|---|
| `GET /kickoff/config` | | default models, rounds, limits, whether cloud is allowed for document review, providers and whether each has a key |
| `GET /kickoff` | | list reviews with question counts for the latest round |
| `POST /kickoff` | `{ "title", "brief"?, "documents"?: [{ "name", "content" }], "drafterModel"?, "reviewerModel"?, "maxRounds"? }` | start a review (brief, documents, or both) |
| `GET /kickoff/{id}` | | the review, current documents with their versions, every round's questions, the steps |
| `GET /kickoff/{id}/documents/{name}/{version}` | | one document version (for comparing) |
| `POST /kickoff/{id}/answers` | `{ "answers": [{ "questionId", "answer" }], "finish"? }` | save the Owner's answers; resumes when all are answered or `finish` is true |
| `POST /kickoff/{id}/summarise` | | write the summary now; unanswered Owner questions are listed as open |
| `POST /kickoff/{id}/retry` | | continue a failed review from the step that failed |
| `POST /kickoff/{id}/cancel` | | stop a review |
| `POST /kickoff/{id}/approve` | | approve a ready review for kickoff (recorded as evidence) |
| `GET /kickoff/{id}/export` | | one Markdown file: summary, question table, documents |
| `DELETE /kickoff/{id}` | | delete a review that is not running |

Statuses: `Running`, `NeedsOwner`, `Ready`, `Approved`, `Failed`, `Cancelled`. Question statuses: `Answered` (quote found in the documents),
`DrafterGap`, `OwnerDecision`. Security rules: [04-SECURITY-MODEL.md](04-SECURITY-MODEL.md).

## Live events (SignalR)

Connect to `/hub` with the `@microsoft/signalr` client and `accessTokenFactory` returning the token. The server broadcasts to all clients:

| Event | Fires when |
|---|---|
| `task` | a task changes state |
| `tool` | a tool call starts or finishes |
| `delta` | the model streams output |
| `approval` | an approval is requested or decided |
| `evidence` | a record is appended |
| `workitem` | a work item changes state |
| `docreview` | a kickoff review changes status or step (id, status, phase, round only) |

Payload shapes follow the corresponding API objects; the web UI in `web/src` is the reference consumer.

## Owner configuration (Owner token only)

All routes refuse an access token with 403, even to read. Not callable by any agent tool.

| Method and path | Purpose |
|---|---|
| `GET /api/settings/configuration` | Per field: `effective`, `saved`, `source` (`environment`/`owner`/`appsettings`/`default`), `overridden`, `editable`, `pendingRestart`. Plus `revision`, `restartRequired`, `precedence`, `status` (file, last validation, last change, load errors), `projectSources`. |
| `POST /api/settings/configuration/validate` | Body `{ allowedRepositoryRoots, workspace: { defaultRoot, strategy, executionMode } }`. Returns `{ valid, roots: [PathReport], workspaceRoot, errors, warnings, changes }`. Creates nothing (it writes and deletes one probe file in each existing folder to test writability). |
| `PUT /api/settings/configuration` | Same body plus `revision` and `confirm`. 200 `saved`/`unchanged`; 409 `confirmation-required` (nothing written) or `revision_conflict`; 422 `invalid` (nothing written). |
| `POST /api/settings/projects/prepare` | Body `{ name, sourcePath, workspaceRoot?, baseBranch?, baselineCommit?, verifyProfile, writeRoots[], useExistingClone }`. Runs every check, changes nothing. |
| `POST /api/settings/projects/register` | Same body plus `confirm`. Makes the disposable clone (or verifies an existing one), verifies it, registers the clone as the project. 409 without `confirm`; 422 with the failing step; 500 `registered-incomplete` if the project was created but its source record or evidence could not be written (the clone is kept). |

`writeRoots` are suggestions: the Developer page pre-fills them for new work items of that project; each work item still sets its own. `GET /api/settings` (read scope) does not include the workspace path. There is no reload endpoint (see [09](09-CONFIGURATION.md)).
