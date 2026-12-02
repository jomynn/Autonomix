# Autonomix: Discovery and Audit

Date: 2026-11-30. Status: for Owner review. Nothing has been implemented, migrated or committed.

Evidence labels used below (spec §6.9):

- **Claimed**: a document says so.
- **Observed**: seen by reading files, code or logs.
- **Executed**: a command or function was run during this audit.
- **Verified**: executed, and the result confirms the stated behaviour.

## 1. What was found

| Material | Location | Notes |
|---|---|---|
| LADCP (live, v0.2.3) | `/Volumes/External/Workspace/ladcp` | TypeScript on Node, 2,190 lines in `src/`. **Not a Git repository.** |
| LADCP runtime data | `ladcp/data` | Evidence logs, ledger, state, reports, 41 worktrees |
| Older LADCP copies | `~/Downloads/ladcp*` | Source snapshots and zips; the live folder differs from them and is newer |
| LADCP target project | `/Volumes/External/Workspace/ThaiLabHub.LIMS` | All 43 work orders point here; it owns the LADCP worktrees and `ladcp/*` branches |
| **Local Agent OS** | **Not found** | See below |

**Local Agent OS.** Searched file names under `/Volumes/External` (5 levels) and the home folder (4 levels), Spotlight, text in Downloads, Documents, Desktop and three agent-related projects, and Google Drive full text. No document or code by that name turned up. Slack was not searched. `openclaw-ai-os`, `team-agent` and `paperclip` look related from their README openings, but nothing identifies any of them as Local Agent OS, and they were not audited. The comparison in section 5 therefore uses only the description in spec §4.1.

## 2. What was and was not reviewed

- Read: `README.md`, `GUIDE.md`, `WORK-ORDER-DESIGN-GUIDE.md`, `package.json`, and the core source (orchestrator, policy, developer, reviewer, verify, workorder, git, run, dashboard server, queue, budget, decisions, state, evidence, config, assist, pm, reset, settings, stall, history).
- Summarised by script: work orders, ledger, run state and evidence logs.
- Not read: the two dashboard HTML modules, three small CLI wrappers, individual report contents, and ThaiLabHub.LIMS governance documents and ADRs (they belong to that product).
- `.env` values were not displayed. No LADCP command that spends API credit or changes a repository was run.

## 3. LADCP implementation status

### 3.1 Capabilities (Observed in code)

| Capability | State |
|---|---|
| Work order as the only way to start work, with validation | Implemented |
| One Git worktree and branch per work order; never commits | Implemented |
| Developer: Claude through the Agent SDK | Implemented, cloud |
| Tool permission function wired as hook and `canUseTool` | Implemented, has bypasses (section 4) |
| Independent verification (runs commands, parses test totals, flags out-of-scope files) | Implemented |
| Reviewer: tool-less Claude call or OpenAI API | Implemented, cloud |
| Owner questions with verbatim answers | Implemented |
| Budget ledger with per-call, per-slice and total caps | Implemented |
| Queue, resume, stall rule, bounded auto-continue, multi-project folders | Implemented |
| Local dashboard (127.0.0.1) | Implemented |
| Append-only JSONL evidence | Implemented, not tamper-protected |
| Local model provider, database, chat, general agents | Absent |
| Automated tests | None found in the project |

Executed: `tsc --noEmit` exits 0 (Node 24, Agent SDK 0.3.319 installed; `package.json` pins it only as `latest`). No end-to-end run was performed.

### 3.2 Operating history (Observed in logs, 8–17 Nov 2026)

- 43 work order files (40 read-only, 3 implement); 161 run starts.
- Latest recorded outcome of 42 work orders: 24 finished, 18 stopped (review rounds, stall, budget or blocked).
- Slice states in saved runs: 32 done, 16 needs owner, 6 queued, 1 blocked.
- 458 developer and 401 reviewer ledger entries; estimated spend USD 58.08.
- 1,188 permission checks, 116 denials. 118 questions to the Owner.

Lesson: question volume and review stalls were the main operating friction. `WORK-ORDER-DESIGN-GUIDE.md` analyses the questions and labels itself an unapproved proposal.

### 3.3 State that must be preserved

- LADCP source has no version history. The folder is the only copy of the current version that was found.
- 41 worktrees under `ladcp/data/worktrees`, registered in ThaiLabHub.LIMS.
  - `WO-007` has one uncommitted modification (`ListingStoreTests.cs`).
  - `WO-035`, `WO-041`, `WO-042` contain untracked `.agents/`, `.codex/`, `AGENTS.md`.
  - The others showed no changes (build output folders excluded).
- ThaiLabHub.LIMS also has non-LADCP worktrees, including three listed as prunable. Do not run `git worktree prune` or `npm run reset` without approval.
- `data/` is ignored by `.gitignore`, so a future `git init` would not capture evidence. Back it up separately.

## 4. Security review of LADCP

### 4.1 Permission function bypasses

Executed: a copy of `policy.ts` was called with sample inputs in a scratch folder. Only the decision function ran; the sample commands did not. Controls (outside read, `rm`, unquoted outside grep) were correctly denied. These were **allowed**:

| Input (read-only mode unless noted) | Why it matters |
|---|---|
| `grep root '/etc/passwd'` | Quoting the path skips the outside-worktree check |
| `grep --file=/etc/passwd x` | Paths inside flags are not checked |
| `rg --pre=./x.sh pattern` | `--pre` runs a program |
| `git grep -Osh pattern` | `-O` runs a program on matching files |
| `git diff --no-index /dev/null /etc/passwd` | Reads any file |
| `git show HEAD:.env`, `head '.env'` | Secret-file rule skipped |
| `ls /Users` | Lists outside the worktree |
| Grep tool on `.`, Glob `/Users/**/*` | Secret rule checks only the root path; Glob pattern unchecked |
| `dotnet test` (read-only), `npm test` (implement) | Runs repository code |

Not verified end to end: whether the Agent SDK or the installed tools would block some of these anyway. In 260 logged allowed shell calls, a pattern search found one listing of the LADCP folder outside the worktree and no use of the other shell patterns. It did not cover Grep or Glob tool inputs.

`GUIDE.md` states that outside reads and secret files are blocked and "tested" (Claimed). The results above contradict that for these inputs.

### 4.2 Design-level gaps (Observed in code, not exploited)

1. **No process sandbox.** Build and test commands run as the Owner's user and inherit the environment, including API keys. In implement mode the developer can edit code that is then executed. `GUIDE.md` acknowledges that tests run repository code.
2. **Approval channel reachable by executed code.** `/api/state` returns the pending question's nonce, the Origin header can be set by any local program, and answers are plain files. Code running as the same user could answer an Owner question.
3. **Approval not bound to action.** Implement mode checks only that a quoted string of 20+ characters exists in the register file. It does not link that text to `editRoots`, commands or slices.
4. **Verification can pass emptily.** With no verify commands, or unparsed or skipped tests, the evidence gate can still be `ok`.
5. **Evidence is editable** by any process running as the same user.

### 4.3 Developer and Reviewer separation

- **Technically enforced:** the reviewer has no tools (`tools: []` plus deny for Claude; a plain API call for OpenAI), a fresh context, and receives only the task, response and evidence.
- **Not provided:** the reviewer never reads source code, so it is a response auditor, not a code reviewer. `REVIEWER=none` returns pass (the verification gate still applies). Separation is within one program and user account, not an OS boundary.

## 5. LADCP compared with Local Agent OS (spec §4.1 description)

| Area | LADCP | Needed for Agent Platform | Reuse |
|---|---|---|---|
| Agent loop | Delegated to Claude Agent SDK | Own runtime with tool calling | Build new |
| Providers | Anthropic, OpenAI | Ollama first, adapters | Build new |
| Tasks | Work orders, slices, one run per project | General task engine, cancel, limits | Reuse concepts |
| Tools and policy | One decision function, shell allowlist | Registry, schemas, central policy | Reuse "single choke point"; replace the string matching |
| Workspace | Git worktrees | Agent and developer workspaces | Reuse worktree lifecycle |
| Verification and evidence | Independent command runs, JSONL | Evidence engine | Strongest reuse |
| Approval | Register quote, verbatim Q&A | Bounded approvals | Reuse the records; redesign binding |
| Limits | Cost, turns, rounds, stall, 20 min command timeout | Duration, iterations, tool calls, cancel | Reuse and extend |
| UI and storage | HTML page, JSON files | React, SQLite, SignalR | Replace |

**Duplication:** none in code, because no Local Agent OS code was found.

## 6. Conflicts between the specification and what exists

| # | Conflict |
|---|---|
| C1 | Spec proposes C#/ASP.NET Core; LADCP is TypeScript. "Reuse" in .NET means porting rules, not code. |
| C2 | Spec is local-first with Ollama; LADCP sends task content to cloud models. |
| C3 | Spec forbids a second agent runtime; LADCP relies on an external one (Agent SDK). |
| C4 | Spec's reviewer may read and verify; LADCP's reviewer sees no code and runs nothing. |
| C5 | Spec requires action-bound approval; LADCP binds to a text quote. |
| C6 | Spec says preserve LADCP Git history, branches and ADRs; the LADCP folder has none. Related branches and decisions live in ThaiLabHub.LIMS. |
| C7 | Spec names two sources to consolidate; only one was found. |

## 7. Local environment (Executed)

.NET SDK 10.0.401. Node 20.20.2 is the shell default; 24.8.0 is in Homebrew (LADCP needs 22+). Ollama is installed with local models up to `qwen2.5:14b` (9 GB), plus `glm-5.2:cloud`, which is a cloud model reached through Ollama. Tool-calling quality of the local models was not tested.
