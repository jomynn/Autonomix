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
The copy contains no `.git`, no symbolic links and no secret-like files. Timeout and cancellation kill the container.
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
- Agents cannot change any of this. *Tested:* cloud off, http cloud, disabled and unknown providers, public address marked local, failover and disabled fallback.

## 3. LADCP findings, and where they stand
| LADCP finding | In Autonomix |
|---|---|
| Permission checks could be bypassed | One policy engine; tools cannot run without its token (tested) |
| No process sandbox | Container execution as above (tested, with the stated limits) |
| Approvals reachable by executed code | Approvals exist only on the Owner API; containers have no network (tested) |
| Approval not bound to the action | Hash-bound, single-use (tested) |
| Empty pass counted as success | Zero tests is a failure (tested) |
| Editable evidence | Hash chain, tamper-evident (tested; not tamper-proof) |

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
Scopes are `read`, `tasks:create` and `work-items:run` (route map in 08-API-REFERENCE.md). Everything not mapped is Owner-only, and that list is a
deny-by-default rule in `Security.RequiredScope`: approvals, Owner decisions, configuration, agents, teams, projects, schedules, model checks and
token and key management can never be done with a token, so a script cannot approve its own actions or mint a broader token. Creation, revocation
and every non-GET use are recorded as evidence (with the token id and name, never the secret). Reads update "last used" at most once a minute.
The UI sign-in refuses an access token. *Tested:* the scope map (including case and `..` tricks), read vs write scopes, owner-only routes, revoked,
expired and altered tokens, the 10-token cap, the secret absent from lists and evidence.
**Limits:** tokens work on loopback only, like everything else; a token is a bearer secret, so anything that can read it can use it until it expires or is revoked.

**Provider keys** can be entered in the UI (Access & keys) instead of only environment variables. They are encrypted with AES-256-GCM in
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
