# Autonomix MVP: Security Model

Status: 2026-12-02. This describes the controls that exist and how each was checked. It does not claim more.
"Tested" means an automated test in `tests/Autonomix.Tests` exercises it. "Observed live" means it was seen working in a real run
(real `qwen2.5:7b` through Ollama, real Docker, real git) on a disposable repository.
No independent third-party review has been done. The author of the code also wrote the tests.

## 1. What is trusted, and what is not

| Party | Trust |
|---|---|
| The Owner (holds the token, edits configuration) | Fully trusted. Only the Owner can approve actions, accept work, and change settings. |
| The Autonomix process | Trusted. It runs with the Owner's operating-system rights. If it is compromised, everything is lost. |
| The model and everything it produces | **Untrusted.** Its output is treated as hostile input. |
| File contents in a workspace or repository | **Untrusted.** They may contain instructions aimed at the model (prompt injection). |
| Code and tests run in the container | **Untrusted.** |
| Docker, the git binary, Ollama | Trusted dependencies. A flaw in them is outside this model. |

## 2. Controls and how each was checked

### Authority: an agent cannot grant itself anything
- **One central policy engine.** Every tool call is checked in the same order: role ceiling, grant, task kind, workspace read-only and write roots,
  path rules, run-profile grant and existence, approval requirement. A tool can only run with an `AuthorizedCall`, whose constructor is internal
  to the policy engine. *Tested:* `Authorized_call_cannot_be_created_outside_the_policy_engine`, `Hostile_calls_are_denied_and_change_nothing`.
- **Role ceilings.** A Reviewer can never hold write or run tools, and the ceiling is checked both when an agent is saved and at every call, so a
  tampered grant in the database is still refused. *Tested:* `Reviewer_role_ceiling_beats_a_tampered_grant`, API test for saving a Reviewer with `write_file`.
- **Approvals are bound to the action.** A SHA-256 over task, workspace, tool and canonical arguments. Single use, expiring, and decidable only through the
  Owner API; no tool exists that could decide one. The task's time limit is paused while it waits. *Tested:* seven approval tests;
  *Observed live:* nothing was written before approval, the approved write happened once, a second decision was refused.
- **The agent cannot edit its own configuration, run profiles, or limits.** Run profiles (image, command, limits) are fixed by the Owner in
  configuration; an agent chooses only a profile id. *Tested:* profile tests; `/api/settings` is read-only.

### Workspace boundaries
- Relative paths only. Refused: `..`, absolute paths, backslashes, control characters, `.git` in any spelling (case, Unicode look-alikes,
  trailing dot/space), secret-like names (`.env*`, keys, `.ssh`, and similar), and any path that passes through a symbolic link. Writes only under
  the task's write roots. The path is checked again immediately before use. *Tested:* 42 adversarial path cases plus tool-level cases.
- **Residual risk:** between the check and the use there is a very small window in which another process on the same machine could swap a
  directory for a link. The re-check narrows it; it does not remove it. Containers never see the live workspace (see below), so the
  window only concerns the platform's own file tools.
- **Residual risk:** secret-name matching is a list. A secret stored under an unusual file name is not recognised. The first defence is that the
  workspaces are disposable and contain no secrets.

### Command and test execution (container)
Agent-supplied code runs only through a run profile, in a throw-away **copy** of the workspace:
`docker run` with `--network none`, read-only root file system, all capabilities dropped, `no-new-privileges`, non-root user (65534),
process, memory, CPU and file-descriptor limits, a size-capped log, fixed environment, the copy mounted read-only, no Docker socket, no host credentials.
The copy contains no `.git`, no symbolic links and no secret-like files. A file or folder that cannot be read stops the run and is named; it is not left out silently. Timeout and cancellation kill the container.
*Tested with real containers (7 tests) and a probe:* uid 65534, no network, read-only mounts, no Docker socket, empty host environment, no capabilities,
a process bomb is contained, huge output is capped, timeout and cancellation leave no container behind.

What this does **not** give you:
- Containers share the host kernel (on macOS, the Docker Desktop virtual machine's kernel). A kernel or runtime escape is not covered. No custom
  seccomp profile is added beyond Docker's default.
- The default configuration does not pin the image by id (`ImageId` is empty). Without a pin, a replaced local image with the same name would run.
  Setting `ImageId` makes the platform refuse a different image. The live runs used a pinned id.
- Only `network: none` is supported. There is no controlled-network mode.
- The test suite's own result is what "verified" means (section 3). A container cannot make a weak test strong.

### Reviewer
Separate agent, separate session, separate **read-only** workspace record on the same worktree. Tools: list, read, search, `get_diff`,
`get_verification`, `submit_review`. It cannot write, cannot run anything, cannot decide approvals, cannot change its own verdict
once submitted. Its verdict is recorded as a *Claimed* statement and is advisory. *Tested:* `Reviewer_cannot_write_run_or_approve_itself`
(write, replace, run profile, an invented `bash` tool, resubmission); *Observed live:* reviewer passed a correct fix.
Limit: the reviewer and the developer use the same local model family in the MVP, so they can share blind spots. "Independent" here means
independent permissions and context, not an independent mind.

### Git and repositories
- Repositories can only be registered strictly inside configured disposable roots (decision Q10). Tested, including the root itself and outside paths.
- The platform runs git without a shell, with a minimal environment, no global or system configuration, hooks and fsmonitor off, and **refuses
  repositories whose own configuration defines programs to run** (filters, diff/textconv commands, hooks path, aliases, includes). *Tested:*
  five configuration keys; a hook script did not run when a worktree was created.
- Agents have no git tool and cannot reach `.git`. Work happens in a separate worktree on a new branch `autonomix/wi-…`.
- **The platform never commits, pushes, merges, resets, cleans, force-pushes or deletes a branch.** *Tested:* after a full run the base branch is unchanged
  and the worktree HEAD is still the base commit. Accepting a work item records the Owner's decision and nothing else; the Owner merges in git.
  (Decision Q9 allows agent commits on work branches; the MVP chose not to implement them.)

### Verification: what "verified" means
The platform, not the agent, runs the project's test profile on a snapshot of the worktree and checks: there is a change; every changed file is
inside the write roots; no change is hidden by `.gitignore`; the tests ran, exit 0, did not time out, total > 0, nothing failed or skipped, and the totals
were parsed from real output. "No tests ran" is a failure. A work item reaches `ReadyForOwner` only if verification passed **and** the reviewer passed
**and** both refer to the same diff hash; any change to the worktree afterwards invalidates both.
*Tested:* claiming success without a change; wrong fix; editing the tests; a hidden `.pyc` file; reviewer asks for changes; edit after verification.
**Limit:** if the Owner lists the tests' folder as a write root, the developer can change the tests. The default guidance and the live runs use `src` only.
Verification shows the tests pass, not that the tests are good.

### Evidence
Every significant event is an append-only record of kind Claimed / Observed / Executed / Verified, hash-chained, with credential-shaped values
redacted. An agent's own statements are always Claimed; only the platform writes Verified. **The chain is tamper-evident, not tamper-proof:**
someone with write access to the database file could rewrite the whole chain consistently. Redaction is pattern-based and can miss unusual secrets.

#### Evidence integrity: what is and is not guaranteed (Owner decision `accept_limited`, work order M1-R4-OWNER-REMEDIATION)

The evidence log has four different kinds of protection. They are not the same claim and should not be quoted as one.

1. **Local crash consistency.** A record and the database's own record of where the log ends (`EvidenceTail`, schema version 3) are written in one SQLite transaction, so after a stop the database holds both or neither. The two files outside the database (`evidence.checkpoint`, `evidence.highwater`) are written after the commit and can only lag it; a start moves them forward when the log, the tail and the hash chain agree. Ids are issued above everything recorded, so an id is not issued twice while those records are intact.
2. **Accidental corruption and truncation detection.** `GET /api/evidence/verify` fails when the newest records were removed, a record was rewritten, one was added outside the app, the tail row is missing or corrupted, or a file names an id above the database's tail. It reports what it can read; where it cannot read something it says so and does not report a healthy log.
3. **External checkpoint comparison.** `--export-checkpoint` writes the end of the log to a file the Owner keeps somewhere the database's machine cannot change, and `--verify-checkpoint` compares the log with it. This is the only comparison that does not depend on files in the data folder. It covers the log only up to the record it was exported at.
4. **Privileged local database tampering.** Not guaranteed. Someone who can write the SQLite file can change evidence records and the tail row together. They are then detected only if a copy outside the data folder (an export) covers the changed records, or if the checkpoint and high-water files, which they would also have to change, still name them.

**Protected against, as tested:** a stop at any stage of an append (before and after the commit, during and after each file write), including the case where the newest record is then deleted; accidental deletion or truncation of the newest records; reuse of an evidence id under the high-water rules; incomplete or corrupted integrity metadata that the verifier can read as such.

**Not guaranteed against:** a privileged actor who rewrites the Evidence records and the `EvidenceTail` row together; a coordinated rewrite of the local integrity files when no exported checkpoint covers the changed part of the log; anyone who controls all the evidence and every input of the verification (the database, the files, the app, the machine).

**Owner decision, `accept_limited`.** The Owner accepted this limit. No independent external anchor is added by this work. The architecture stays: the tail in the database, the local checkpoint and high-water files, and the exported checkpoint. Exports are the control for the fourth case, and only as often as the Owner makes them. Verification is read-only and always has been.

### API and UI
Loopback only (non-loopback listen addresses are refused at startup). Owner token: random, stored in a 0600 file in the data folder (not in any workspace),
compared in constant time, required for every `/api` and `/hub` call except `/api/health`. The token is typed into the UI and kept in `sessionStorage`; it is not in the served bundle.
Host header must be loopback (blocks DNS rebinding) and a browser `Origin` must be this app or the local dev server (blocks other web sites). Security headers and a CSP are set.
*Tested:* missing/wrong token, token in query string rejected for REST, wrong Host, foreign Origins, non-loopback listen, token not in settings.
**Limits:** plain HTTP; any process running as the same user can read the token file or talk to the port; there is one Owner and no user management.
The UI was type-checked, built and served, and its responses were checked with HTTP calls, but **it has not been exercised in a real browser by me**,
so layout and interaction defects are possible.

### Models
The default provider is Ollama on a loopback address. Names ending `:cloud` and models the server marks as remote are refused, even if installed (`glm-5.2:cloud` is installed on this machine and is listed but blocked). *Tested.*

**Additional providers (Owner decision, 2026-12-02: local plus opt-in cloud).** The Owner may configure OpenAI-compatible providers under `Autonomix:Providers` and address them as `@name/model`. Rules, enforced when an agent is saved and again on every call:
- A provider marked local must resolve to a loopback or private-network address (10/8, 172.16/12, 192.168/16). A public host marked local is refused, so a cloud service cannot be mislabelled.
- A cloud provider needs `AllowCloud: true` (off by default), must use https, and must be enabled. **When it is on, prompts, file excerpts and tool results for agents using that provider leave this machine.**
- Three wire formats are supported (`Kind`: openai, anthropic, gemini). All go through the same policy and evidence logging. A vendor kind with no `BaseUrl` uses the vendor's https address, so it must be marked `Cloud` or it is refused. Gemini model names are restricted to plain names because they become part of the URL path.
- API keys are read from an environment variable named in configuration and sent only in request headers (never in URLs, which are more likely to be logged). They are not stored in configuration, settings output or the evidence log.
- Each cloud call writes a `provider.cloud_call` evidence record (provider, kind, model, message and tool counts; no content). Failover to a fallback provider writes `provider.failover` and the fallback passes the same policy.
- **The Reviewer and the Auditor stay on local models** (M2, ENH-017). A Reviewer with a model that is not local, or whose fallback is not, cannot be saved, and a stored one fails its run before anything is sent, whatever `AllowCloud` says. `Review.RequireLocalModel: false` lifts this for the Reviewer only, and `AllowCloud` then still decides. The audit's model is always local. If the local model cannot answer, the run or audit fails with the reason; nothing else is tried. *Tested* with fake providers. A Developer or General agent on a local provider that has a cloud `Fallback` still fails over to it when `AllowCloud` is on, as the Owner configured, and that is recorded.
- **Every answer records who gave it.** `model_turn` holds `provider`, `model` (the one that answered, also after a failover) and `askedModel`. The Map shows that record next to each agent run, not the agent's present setting. Runs from before this show "not recorded". An Ollama reply that names a remote host fails the turn, whatever the model is called; the prompt has then already been given to the local Ollama server.
- Agents cannot change any of this. *Tested:* cloud off, http cloud, disabled and unknown providers, public address marked local, failover and disabled fallback.

## 3. LADCP findings, and where they stand
| LADCP finding | In Autonomix |
|---|---|
| Permission checks could be bypassed | One policy engine; tools cannot run without its token (tested) |
| No process sandbox | Container execution as above (tested, with the stated limits) |
| Approvals reachable by executed code | Approvals exist only on the Owner API; containers have no network (tested) |
| Approval not bound to the action | Hash-bound, single-use (tested) |
| Empty pass counted as success | Zero tests is a failure (tested) |
| Editable evidence | Hash chain plus a checkpoint file, tamper-evident (tested; not tamper-proof; see below) |

**Evidence checkpoint (ENH-001).** A hash chain alone cannot show that the newest records were cut off. So the app also keeps `evidence.checkpoint` in the data folder: the id and hash of the newest record. It is written after each commit. Before every append the stored record at the checkpoint id is compared with the checkpoint (one row). On a mismatch the failure is saved in the file (expected, found, first seen), the checkpoint stops moving, and the failure survives restarts. Appends still continue, with ids above anything issued before. Only a future Owner command may clear a failure; none exists yet. `GET /api/evidence/verify`, `/api/status`, the Evidence page and the NEXORA Map all report `ok: false` for a failed, a missing or an unreadable checkpoint. A database upgraded from before this feature gets its baseline at the upgrade; deletions before that cannot be ruled out, and the check says so. Verification never writes. The message for a mismatch names both causes: records removed or replaced, or a power loss that left the checkpoint file ahead of the database (the file is flushed to disk before the app moves on, which costs about 5 ms per append against 0.3 ms without; set `Autonomix:EvidenceCheckpointFlush` to `false` only if you accept that a crash may then leave it behind). The two commands open the database read-only, never immutable (they run beside the live app), and any database or file error ends them with a short message and exit code 2. A kill can leave `evidence.checkpoint.tmp-*` files; the next start removes them while holding the instance lock. To restore a backup without latching a failure, follow the steps in [09-CONFIGURATION.md](09-CONFIGURATION.md). **Limit (see "Evidence integrity: what is and is not guaranteed" above):** someone who can rewrite both the database and the checkpoint file is not detected. Only an exported copy kept elsewhere shows that: `--export-checkpoint <file>` (refused while a failure is latched) and `--verify-checkpoint <file>`. A second small file, `evidence.highwater`, records the highest evidence id issued, written after each commit; ids are always numbered above it, new evidence is refused if neither it nor the checkpoint can be used, and the check fails when it names an id above the log's newest (docs/20, round 2 and 3). From schema version 3 the database also keeps the end of the log itself (table `EvidenceTail`, written in the same transaction as every record); the two files may only lag behind it, and deleting the newest record fails the check even if the files do not yet name it (docs/20, M1-R3-FIX-01).

LADCP itself was **not** modified, fixed or run, and its backup is intact. These findings are addressed in Autonomix, not in LADCP.

## 4. Known gaps (not yet done or not claimed)
- No independent review; no fuzzing; no penetration test.
- Concurrency is 1 task at a time.
- Cancellation and restart recovery are tested with a scripted model and real containers; they were not tested through the browser UI.
- Model quality: on a one-line bug the local 7B model fixed the work item in one of two live attempts. The first attempt failed because the prompt did not name the run profile (fixed). This is an anecdote, not a measurement.
- Cloud providers are opt-in and off by default, no network-enabled run profiles, no commits by agents, no push.


## Hand-off and schedules (added 2026-12-02)

- **`hand_off` tool.** A General agent can ask another General agent to do a task. The role ceiling excludes Developer and Reviewer agents from holding it and from being its target, so the work-item pipeline cannot be bypassed. The policy engine forces **Owner approval on every call**, whatever the agent's grants say, and the approval is bound to the exact target and message. The new task gets its own empty sandbox with no write roots and runs under the target's own grants and approvals. An agent cannot hand a task to itself. Because each hop needs approval, a chain of hand-offs cannot run away unattended. *Tested:* approval is required and nothing starts before it, role ceiling, self, Developer and unknown targets.
- **Schedules.** Only the Owner (through the authenticated API) can create, change, run or delete them; no tool exists for agents to do so. Only General agents can be scheduled. Each schedule has its own sandbox with no write access, a 5-minute minimum interval and a cap of 20. A schedule is skipped while its previous task is unfinished, and after downtime it runs once rather than once per missed slot. Calls that need approval wait for the Owner like any other. Evidence records: `schedule_created/updated/deleted/fired/skipped/failed`. *Tested:* role and interval validation, firing, skipping, paused schedules.
- **Not included:** inbound webhooks. They would add a network entry point that starts agent work and need their own design (secrets, signature checks, rate limits).

**Anthropic and Gemini providers: test status.** Request building and response parsing are tested against stubbed servers only. They have not been run against the live services, so a vendor-side format change or an unsupported schema keyword would first show up as a provider error at run time.

**Cloud gate: adversarial testing (2026-12-02).** `CloudGateAdversarialTests.cs` attacks the gate. It found and fixed two real leaks in the provider code:
1. *Redirects.* .NET strips the `Authorization` header on a cross-host redirect but forwards custom headers, so a provider answering `307` could have carried `x-api-key` to another host. Provider calls no longer follow redirects; a 3xx is an error. *Tested with two real local servers: the second never receives a request.*
2. *Key echoed in an error.* A vendor error body that repeats the key put it into the exception text, which ends up in task errors and logs. The router now replaces the exact key with `[REDACTED]`. (The pattern-based redactor would not catch an arbitrary key.)

Also tested and holding: cloud off means no request and no evidence; turning `AllowCloud` off applies on the very next call; a missing key stops the call before it is sent; provider names are case-insensitive but never bypass the gate; agents cannot be saved or switched to a cloud or unknown model while cloud is off; spoofed "local" addresses (metadata address, `0.0.0.0`, IPv4-in-IPv6, user-info trick, look-alike names, non-http schemes) are refused; failover to a cloud provider is refused while cloud is off and sends nothing; circular fallbacks stop after a few hops; cloud-call evidence never contains the prompt or the key; the settings, status, monitor, agents and evidence endpoints never show a key value; no HTTP route can change provider configuration.

**Known and accepted:** a fallback that points at a cloud provider sends the prompt to the cloud when the local provider fails, if `AllowCloud` is on. It is logged (`provider.failover`, then `provider.cloud_call`) but not blocked. Only configure such a fallback if you want that. A host name that resolves to a private address at check time could be re-pointed by whoever controls its DNS before the connection is made (DNS rebinding); the risk is limited to names the Owner put in configuration.

## Access tokens and provider keys (added 2026-12-02, Owner-approved)

**Access tokens** let scripts and tools call the API without the Owner token. A token is `amx_pat_` followed by 48 hex characters (192 random bits).
Only its SHA-256 hash and a short prefix are stored; the secret is returned once, at creation. Every token has an expiry (1 to 90 days); at most 10 are active.
Scopes are `read`, `tasks:create`, `work-items:run`, `mcp:invoke` and `audit:read` (route map in 08-API-REFERENCE.md). Everything not mapped is Owner-only, and that list is a
deny-by-default rule in `Security.RequiredScope`: approvals, Owner decisions, configuration, agents, teams, projects, schedules, model checks and
token and key management can never be done with a token, so a script cannot approve its own actions or mint a broader token. Creation, revocation
and every non-GET use are recorded as evidence (with the token id and name, never the secret). Reads update "last used" at most once a minute.
The UI sign-in refuses an access token. *Tested:* the scope map (including case and `..` tricks), read vs write scopes, owner-only routes, revoked,
expired and altered tokens, the 10-token cap, the secret absent from lists and evidence.
**Revocation is durable** (Owner decision `durable`): the revoke is stored in the database before it is reported as done, so a revoked token stays revoked after a restart, and it does not depend on the evidence record. If it cannot be stored the Owner is told it was NOT completed and the token is refused by the running program only; a token whose stored state cannot be read is refused (HTTP 503). A revoked token loses all access at once (Owner decision): the revoke aborts every request of that token that is still open (REST requests with a body still arriving, `/mcp`, and the live-event connections, WebSocket, server-sent events and long polling) and stops events going to it; new requests are refused. A request that was already let in cannot store a change after the revoke is acknowledged, except to close what it had already started: the record of a run or gateway call that took place, and the status of a work item put back. A verification result that comes after the revoke is not stored (docs/20 "M1-R8") (see docs/20 "M1-R5-FIX-02" for exactly what that covers). Agent runs that were already created continue; the Owner can cancel them. A connection also ends when its token expires, a request admitted before `ExpiresAt` cannot store anything at or after it, and at `now == ExpiresAt` the token is expired everywhere (one injected clock, docs/20 "M1-R6 additions"). An Owner-token connection is never cut by this. Details and tests: docs/20 "M1-R4", "M1-R5-FIX-01" and "M1-R5-FIX-02".

**Limits:** tokens work on loopback only, like everything else; a token is a bearer secret, so anything that can read it can use it until it expires or is revoked.

**Provider keys** can be entered in the UI (Governance → Access → Provider API keys) instead of only environment variables. They are encrypted with AES-256-GCM in
`<data>/provider-keys.json` under a random master key in `<data>/secrets.key`, both mode 0600, with the provider name bound in as associated data.
The API never returns a key, only a last-4 hint; evidence records set/remove without the value. An environment variable, when set, is used instead.
A stored key does not enable cloud use: the cloud gate (`AllowCloud`, decision Q3) is checked before any key is read.
**Limit, stated plainly:** the master key sits next to the encrypted file, so this protects against keys showing up in the database, logs, backups
of the database or a casual look at the file, NOT against someone who can read the whole data folder as this user. The Owner chose this over the
macOS Keychain for portability. Copying the data folder copies the keys.

## Document review before kickoff (added 2026-12-02, Owner decision: Q3 amendment)

**What leaves the machine.** The Owner's brief and the kickoff documents (and the Owner's answers to open questions) are sent to the cloud
providers configured as drafter and reviewer (by default OpenAI and Anthropic). Nothing else: the calls carry **no tools**, so neither model can
read files, the repository, the database or run anything. The page says so before a review starts.

**How the gate is scoped.** `CloudScopes: ["document-review"]` lets a cloud provider be used while `AllowCloud` stays off, but only by a model call
whose `Purpose` is `document-review`. The purpose is set by platform code in `DocReviewService`; agent runs, chat, developer and code-review tasks
never set one, so a cloud model on an agent is still refused when it is saved and on every call. Unknown purposes, and the right purpose in the
wrong case, are refused. Cloud calls write `provider.cloud_call` evidence with the purpose. *Tested:* scope on/off, agent call refused with the
scope on, agent save refused, unknown purpose refused, evidence carries the purpose.

**Honesty checks.** Every "answered" question must carry a quote that the platform finds in the documents (whitespace, Markdown emphasis and
quote styles ignored); otherwise it is moved back to a gap and flagged. The drafter is told never to invent business decisions and to leave
`[OWNER DECISION NEEDED: …]` markers, which the platform turns into Owner questions even if the reviewer missed them. The final question table
is built by the platform from checked data; only the overview and the readiness verdict are written by the model. *Tested.*

**Limits.** Owner-only API (`/api/kickoff`, even for reading: no access token scope covers it). Up to 20 documents, 60,000 characters each,
200,000 in total; 1 to 5 automatic rounds; a model reply that is not valid JSON twice fails the step (Retry continues from it). A review that was
running when Autonomix stopped is marked failed at the next start and never resumes on its own. Evidence records counts and sizes, never text.
**Not claimed:** what the providers do with the text (their retention policies apply); that the reviewer's questions are complete; that a quote
which exists in the documents really answers the question (the Owner reviews the table before approving).

## MCP servers (added 2026-12-02, off by default)

Tools from MCP servers are a new way for outside code and outside text to reach agents. The design keeps them inside the existing path: every MCP call goes through the same schema check, policy engine, approval and evidence as a built-in tool. Details and the Owner workflow: [12-MCP.md](12-MCP.md).

- **Off unless the Owner turns it on** (`Mcp.Enabled`). Off means no MCP tool is listed, granted or run, and the MCP API refuses everything.
- **Nothing is visible until the Owner approves.** A registered server is Pending. Approval pins the exact tool list (a SHA-256 over names, descriptions and schemas) and the image id the Owner reviewed. Approval is refused if the tool list or the image changed between the review and the approval.
- **Drift turns a server off.** Each container start re-reads the tool list and image. Any difference marks the server Drifted, hides its tools and fails the call, until the Owner approves again. Agents only ever see the pinned descriptions, never the server's live text.
- **Approval on every call by default.** Only a tool the Owner marks Read can be set to run without approval.
- **Role ceiling.** Reviewers can never hold or call MCP tools. Built-in tool names cannot be taken by an MCP tool.
- **Container.** stdio servers only, run with no network, read-only root, all capabilities dropped, no new privileges, user nobody, memory/CPU/process limits, and nothing of the host mounted. The image is never pulled.
- **Output.** Redacted, cut to the server's limit and wrapped as `<tool-output … trust="untrusted">`. Images and binary content are dropped. Server stderr is discarded.
- **Server requests are refused.** A server cannot ask the platform to call a model (sampling), list roots or ask the Owner anything.
- **No credentials.** Environment values that look like credentials are refused, so the database never stores one.

*Tested* (`McpTests.cs`, with a scripted server, no Docker): off by default, pending servers expose nothing and cannot be granted, approval pins the reviewed list, approval by default, auto-allow only for Read, reviewer refused on save and on call, description drift and image drift turn the server off, disabled server denied, timeout restarts the server, container arguments, unsafe server definitions refused, manifest hash, and the stdio JSON-RPC client (handshake, paging, refusing a server's sampling request, oversized message).

*Live-checked* on 2 December 2026 with a real stdio server in a real container and a local model: approval flow in the UI, auto-allowed and approval-gated calls, container flags, drift on a rebuilt image, evidence chain. *Review fixes (PR #5):* approval also pins the reviewed image; starting gets its own time budget, separate from the call limit; a server that never lists its tools cannot hang a review; a call that waited is re-checked against the server's current status; malformed results become tool errors; the untrusted wrapper always keeps its closing tag; integer arguments must be numbers; agents keep MCP grants they already hold while the server is off. **Known limits:** argument checks cover the top level of a server's schema only (the server checks the rest); prompt injection in tool output is marked but cannot be prevented; remote (HTTP) servers and servers that need credentials are out of scope until a further Owner decision.

## Agent wiki (added 2026-12-02, off by default)

Each agent can keep long-term notes in its own wiki (details: [13-AGENT-WIKI.md](13-AGENT-WIKI.md)). Notes outlive the task that wrote them, so text an agent once read can come back in later tasks. Controls:

- **Off unless the Owner turns it on** (`Wiki.Enabled`).
- **Own wiki only.** The agent comes from the call context, never from the arguments.
- **Role ceiling.** Writing is its own kind, `Memory`, which Reviewers can never hold or call.
- **Same path as every tool.** Schema check, policy engine, optional approval, and evidence for every write, delete and restore.
- **Untrusted markers.** Page content is marked untrusted, and a page cannot close its own marker. Titles and summaries (which reach the system prompt) are single lines without angle brackets.
- **Redaction and budget.** Content is redacted before it is stored. The size budget (400,000 characters by default) is enforced on every write.
- **Owner can undo.** Earlier versions are kept, and the Owner can see, edit, delete and restore every page.

*Tested* in `WikiTests.cs`, mutation-checked. **Known limit:** persistent prompt injection is reduced, not prevented.

## MCP gateway (added 2026-12-02, Owner-approved, off by default)

The gateway lets programs outside Autonomix reach the local model. The Owner approved it with three limits: loopback only, Roblox Studio only, and a dedicated token scope. Guide: [14-MCP-GATEWAY.md](14-MCP-GATEWAY.md).

- **Same request gate as the API.** `/mcp` goes through the same checks: a loopback host, a browser origin of this app or the dev server, then a token. Only an access token with `mcp:invoke` is accepted. That scope reaches nothing under `/api`, and the Owner token is refused at `/mcp`. *Tested* in `GatewayApiTests`.
- **Text in, text out.** A call gets the agent's instructions, a fixed untrusted-input note and the message, with an empty tool list. A caller can make the model say things but cannot make it act. *Tested*: the model request has no tools.
- **Local models only.** Publishing and every call check that the model and its fallback chain are local (`ProviderPolicy.WhyNotLocal`). *Tested*, including an agent moved to a cloud model after it was published.
- **Bounded use.** Per-token requests per minute, a global cap on concurrent model calls, a call timeout, and size limits on the message, the request and the answer.
- **Evidence without content.** Every request is `access_token.used`, and every call is `mcp_gateway.call` with lengths and a hash. Neither stores the text. *Tested*.

**Known and accepted:**
- Prompt injection by callers is expected. In a live test, `qwen2.5:7b` repeated its instructions when asked, so a published agent's instructions must hold nothing secret.
- Anything on this machine holding a valid token can call the gateway. Revoke the token to stop it.
- Published Roblox games cannot reach the gateway. That would need a public endpoint, which was not built.

## Local audit before merge (added 2026-12-02, Owner-approved)

Accepting a work item needs a passed audit of the exact diff in the worktree. The audit is bound by diff hash: any change after it means a new audit. Guide: [15-PRE-MERGE-AUDIT.md](15-PRE-MERGE-AUDIT.md).

- **Fixed checks.** The deterministic checks are platform verification of this diff and a scan of added lines for secrets. The scan stores the file and line, never the match. *Tested* in `AuditCheckTests` and the Docker workflow test: Accept is refused with no audit, refused after the worktree changes, and allowed once the content is back to exactly what was audited.
- **Changed dependency manifests are a warning, not a pass.** There is no offline vulnerability data, so nothing is claimed about whether a package is safe.
- **The local model's review can only block.** Its pass is a claim. A missing, unreadable or non-local verdict counts as a failure. *Tested*.

**Known and accepted:** a determined diff could talk the local model into a pass. The deterministic checks and the Owner's own reading of the diff are what stand behind an Accept.


**Who asked and which model.** Every audit stores them in the work item and in its evidence record. An older audit shows "not recorded".

**The `audit:read` scope (M2, ENH-004).** For someone who checks but must not act. It reaches three routes, all `GET`: `/api/audits`, `/api/audits/{workItemId}` and `/api/nodes/{id}/export`. Everything else is `403`, `/hub` and `/mcp` included, and so is any route added later until someone decides otherwise. It cannot be combined with another scope, and a stored token that mixes it is refused everywhere. A `read` token does not reach these routes. An auditor cannot start, approve, decide or write: accepting stays with the Owner. *Tested* in `AuditorAccessTests` against the application's own route table. What a bundle discloses is in [23-AUDIT-BUNDLE.md](23-AUDIT-BUNDLE.md).

## Owner-managed settings and disposable workspaces (added 2026-12-17)

| Control | How it is enforced |
|---|---|
| Only the Owner changes configuration | `/api/settings/configuration*` and `/api/settings/projects*` are Owner-token only, for every method including GET (`Security.RequiredScope` returns no scope, so an access token gets 403 whatever its scopes). No agent tool receives `OwnerConfigService`, `OwnerConfigState` or `WorkspaceManager` (test `No_agent_tool_can_reach_the_configuration_services`). Scheduled agents run through the same tools. |
| Validate everything, save nothing partial | The whole proposal is validated server-side; one bad value saves nothing. A change needs `confirm: true`, otherwise the changes are listed and nothing is written. |
| Atomic, recoverable | Temporary file (mode 600), flush, rename; previous file kept as `.prev`. If recording in evidence fails, the previous file is restored. |
| Concurrent saves | A revision number: a save made from a stale revision gets 409; one gate serialises writers. |
| Path safety | `PathRules`: absolute only; no `.`/`..`; no control characters; no `.git`, secret or credential segments; the path itself may not be a symbolic link; the canonical path is what is stored (a retargeted link cannot move a root); fewer than three levels, `/`, home folders and system folders refused; may not contain or be the data folder (only `<data>/repos` is allowed inside it) or the application; may not overlap a registered source repository; must be writable (probe file) with at least 512 MB free; a folder that is itself a Git repository cannot be a root. |
| Source never writable | A source must be outside every allowed root and the data folder; it is only read, to make a clone. Agents write only inside a work item's worktree, which is made from the clone below the data folder. Registration checks the source's HEAD, refs and status are identical before and after. |
| Evidence | `owner_config.changed` (before and after values, revision) and `project_registered_from_source`. Only paths and commit ids are recorded; evidence goes through the existing redactor. |

Not changed: agents, Reviewer read-only, Test Agent, no push/merge/deploy, verified-only unlock, NEXORA Map read-only.

## Where a revoked or expired token stops (added 2026-12-18, Owner decision, M1 round 7)

A token is checked, with one rule (`TokenClock.Expired` through the injected `TimeProvider`: expired when now >= ExpiresAt; and "blocked" once a revoke has started), at these points: when a request is admitted; again just before the handler runs; inside every save (the commit section; the exceptions are listed in docs/20 "M1-R8"); and, for events, **for each connection immediately before the event is handed to SignalR**. Open connections and requests in progress are cut when the revoke starts and when the expiry timer runs.

**Stated limit.** The last application check is not the transport. An event that has already been handed to SignalR for a connection may still arrive on it; a side effect already started outside a save (a file written, a git command) is not undone. **Owner decision: a window that remains between the last application check and the transport is a documented limit, not a merge blocker.** Owner connections are never cut.

## Backups (added in M2, ENH-018)

- Only the Owner token can make or list one. No route downloads, restores or deletes one, and no agent tool reaches the folder.
- The Owner token and the key files are never copied. A backup is not encrypted: it holds conversations, code excerpts and the hashes of access tokens. Its folder is readable by this user only (not on Windows, where the parent folder's rights apply).
- Database, checkpoint and high-water file are copied while no evidence can be written and no one else can write to the database, so they belong to one moment.
- Each backup is recorded as `backup_created` with the hash of every file. A backup that was rewritten together with its manifest no longer matches that record, or a checkpoint kept elsewhere; `--check-backup` alone cannot see it.
