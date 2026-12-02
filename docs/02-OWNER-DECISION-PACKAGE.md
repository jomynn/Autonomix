# Autonomix: Owner Decision Package

Date: 2026-11-30. Everything here is a **PROPOSAL**. No item is approved until the Owner says so. Evidence is in [01-AUDIT.md](01-AUDIT.md).

## 1. Recommendation in brief

Build Autonomix as a new .NET modular monolith in this folder. Keep LADCP unchanged and usable, treat it as the reference design, and port its proven rules with tests. Do not give any agent process execution until it runs isolated.

## 2. Unified architecture

One ASP.NET Core host, one SQLite database, one React UI, SignalR for streaming. Modules are projects with one-way dependencies:

```
Web (React/Vite)
  └─ Api (REST + SignalR)
       ├─ Developer      projects, repositories, worktrees, developer/reviewer profiles, verification
       └─ Platform
            ├─ Agents     runtime loop, sessions, context
            ├─ Tasks      queue, background run, cancel, limits
            ├─ Tools      registry, schemas, executor
            ├─ Providers  Ollama adapter first
            ├─ Policy     the only path to a tool
            ├─ Approvals  action-bound
            ├─ Evidence   append-only records
            └─ Workspace  roots, file operations, artifacts
                 └─ Persistence (EF Core, SQLite)
```

Rules:

- Developer depends on Platform, never the reverse. There is one agent loop.
- The tool executor accepts only a policy decision object, so a tool cannot be called around the policy.
- Developer and Reviewer are two agent profiles on the same runtime with different grants.

## 3. Security model

**Grants instead of levels.** Each task gets explicit capabilities: `fs.read(roots)`, `fs.write(roots)`, `proc.run(profile ids)`, `net` (none by default). L0 to L3 from the spec become presets. L4 is deferred.

| Control | Proposal |
|---|---|
| Shell | None. Only Owner-defined command profiles (fixed argument lists) |
| File access | Typed tools; resolve symlinks, then check the real path against roots; deny secret files on every read and search |
| Process execution | In a container, no network by default, empty environment, workspace mounted only |
| Approval | Bound to task, tool, exact arguments hash, expiry; single use |
| Approval channel | Authenticated; database and token not reachable from executed code |
| Evidence | Claimed / Observed / Executed / Verified; hash-chained (detects tampering, does not prevent it) |
| Verification | "No tests ran" or skipped tests is never a pass |
| Reviewer | Read-only grant enforced by policy; separate context; this is application-level separation, not OS isolation |
| Secrets | Stored outside the database and workspaces; redacted from logs and evidence |

Limit to state plainly: without OS isolation, workspace boundaries cover tool calls only, not code an agent causes to run. Containerised verification needs a design check for test suites that start their own containers, as ThaiLabHub.LIMS does.

## 4. Reuse and repository strategy

| LADCP element | Action |
|---|---|
| Worktree per work, Owner-only commit | Keep as policy |
| Independent verification and test-total parsing | Port with tests |
| Deterministic gate over reviewer verdict | Port, close the empty-pass gap |
| Reviewer rubric (evidence, scope, governance) | Reuse text |
| Verbatim Owner answers, resume, stall rule, limits | Port the behaviour |
| Work order format | Later: importer, optional |
| Shell string allowlist, JSON state files, HTML dashboard | Do not port |

Repository: one new Git repository in `/Volumes/External/Autonomix`. LADCP stays where it is. Its data and worktrees are not moved. Retirement is a separate decision after parity is demonstrated.

## 5. MVP scope

**In:** agent configuration; Ollama chat with streaming; sessions and persistence; task engine with background run, cancel and limits; tools `list`, `read`, `search`, `write` and `run profile`; policy, approvals, evidence; project and worktree selection; one developer task followed by review and verification; UI for dashboard, agents, tasks, developer workspace, logs, artifacts, settings.

**Deferred:** everything in spec §12, plus cloud providers and a Claude executor, parallel task execution, work order import, multi-project PM view, and a budget ledger (needed only once a paid provider is added).

## 6. Work packages (proposed order)

| WP | Content | Exit evidence | DoD items (spec §16, numbered 1–15) |
|---|---|---|---|
| 0 | Backup LADCP; create repository; local model tool-calling spike | Spike results on installed models; go or no-go | — |
| 1 | Solution skeleton, persistence, agent configuration | Tests; restart keeps data | 1, 15 |
| 2 | Ollama provider, streaming chat, sessions | Live run against Ollama | 2 |
| 3 | Task engine, cancel, limits | Cancel and timeout tests | 3, 4, 9, 10 |
| 4 | Tools, policy, workspace | Adversarial tests, including every case in audit §4.1 | 5, 6, 7 |
| 5 | Approvals, evidence, activity view | Replay and tamper tests | 8, 11 |
| 6 | Developer plane, isolated command profiles | Bounded change in a test repository | 12, 14 |
| 7 | Reviewer workflow | Write attempts denied; findings recorded | 13, 14 |
| 8 | UI completion and full end-to-end run | Report mapping all 15 items to evidence | all |

## 7. Main risks

| Risk | Effect | Mitigation |
|---|---|---|
| Local models (7B–14B) may not handle coding tasks or reliable tool calls | Developer agent not useful | WP0 spike with pass criteria before building; provider adapter keeps a cloud option |
| Rewrite loses LADCP behaviour | Regression in governance | Write behaviour tests from LADCP code first; keep LADCP running |
| LADCP has no version history and bypasses | Loss, or unsafe unattended runs | Decisions Q4 and Q5 |
| Container isolation complexity | Delay | Decide in Q6; ship without process execution if unresolved |
| Local Agent OS requirements surface late | Redesign | Q1 |
| MVP too wide | Never finishes | Stop after each work package with evidence |

## 8. Questions for the Owner

Reply like `Q1: …, Q2: a`. "Accept recommendations" approves the recommended option for Q2–Q10 as written; Q1 still needs your input.

**Q1. Where is Local Agent OS?**
(a) Give the path or document. (b) It is only an idea; spec §4.1 is its full definition. (c) It is one of `openclaw-ai-os`, `team-agent`, `paperclip` (say which).

**Q2. Backend stack?**
(a) *Recommended:* .NET 10 and React, port LADCP rules. (b) TypeScript, extend LADCP code: faster reuse and direct Agent SDK use, but differs from the spec.

**Q3. Meaning of local-first?**
(a) *Recommended:* Ollama only in the MVP; cloud models (including `:cloud` models in Ollama) blocked unless enabled per agent later. (b) Cloud developer and reviewer allowed in the MVP.

**Q4. LADCP permission bypasses?**
(a) *Recommended:* approve a small separate fix with tests before any further unattended LADCP run. (b) Leave unchanged and use only on trusted repositories. (c) Stop using LADCP now.

**Q5. Protect LADCP's current state?**
(a) *Recommended:* make a copy of the whole folder, including `data/`, to `/Volumes/External/Backups` (it contains `.env` with API keys, so the copy will too). Nothing in place changes. (b) Also run `git init` in LADCP and make a first commit. (c) Neither.

**Q6. Process execution isolation?**
(a) *Recommended:* container required before any agent-triggered command. (b) Host execution with fixed profiles and a clean environment, accepting that executed code is not confined.

**Q7. Reviewer capability?**
(a) *Recommended:* reads the diff, files and evidence, read-only; verification is run by the platform. (b) As LADCP: response and evidence only. (c) Reviewer may also run test profiles.

**Q8. MVP scope and order in sections 5 and 6?**
(a) *Recommended:* approve as written. (b) Change it. (c) Platform only (WP0–5) first, developer plane in a second approval.

**Q9. Git authority for the implementation agent in the Autonomix repository?**
(a) *Recommended:* may commit on work package branches; Owner merges; no remote and no push. (b) Owner commits everything. (c) Commit and push to a remote you name.

**Q10. Acceptance target for the developer workflow?**
(a) *Recommended:* a small throwaway test repository. (b) ThaiLabHub.LIMS, read-only tasks only.

## 9. Spec §15 checklist

| Criterion | State |
|---|---|
| Existing documentation reviewed | Done for LADCP; Local Agent OS not found |
| Implementation status assessed | Done by reading and a type check; no end-to-end run |
| Existing decisions identified | Partial: Owner requests recorded in LADCP code comments and guides; no LADCP ADRs or register; LIMS governance not reviewed |
| Conflicts, reuse, architecture, repository, security, MVP, deferred, risks, questions | Proposed here and in the audit |
| Owner approval | **Pending** |

Implementation starts only after your approval, beginning with WP0.
