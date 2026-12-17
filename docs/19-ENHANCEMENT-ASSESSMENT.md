# Next-generation enhancement assessment

Date: 2026-12-17. Base: `main` at `1ad066d`.

**Where the list comes from.** No ENH-001 to ENH-020 backlog exists in the repository or the request. At the Owner's choice, the 20 candidates below were **derived from the code, the docs and the open findings**. They are a proposal, not the Owner's list. If the Owner's own list turns up, map it onto these rows.

**How this was made.** By reading `docs/07`, `08`, `18`, the entities, the policy, provider, audit, access-token, schedule and database-upgrade code, the API route table and the web router. Nothing was run, built or changed in the application. Where a row rests on a doc and not on code I read, it says so. No implementation was started.

## 1. What already exists (do not rebuild)

| Capability | Where | Note |
|---|---|---|
| One agent loop; Developer, Reviewer and General are profiles on it | `Platform/Agents`, `Policy/PolicyEngine.cs` | `AgentRole { General, Developer, Reviewer }`. **There is no Auditor role.** |
| Platform-computed verification; agents only ever `Claimed` | `Evidence`, `WorkItemService` | `Verified` is written by the platform alone. |
| Reviewer chains and teams, reviewers do not see each other's verdicts | `Developer/TeamService.cs`, `WorkItem.ReviewsJson` | Reviews are advisory and bound to a diff hash. |
| Pre-merge audit by a **local** model, bound to the diff hash | `Developer/AuditService.cs` | Four checks. The model can only block. Triggered by the Owner. |
| Hash-chained evidence, `GET /api/evidence/verify` | `Evidence/EvidenceService.cs` | Tamper-evident; tail removal not detected (finding B). |
| Task graph, blockers, dependencies, impact, strict completion | `Developer/TaskGraph`, `Map` | Five levels. Only verified completions unlock. |
| NEXORA Map, read-only, three GET routes | `Api/MapEndpoints.cs`, `web/src/map` | A test enforces that it imports only `get`. |
| Local models first; cloud gated by `AllowCloud` and `CloudScopes` | `Providers/ProviderPolicy.cs` | Ollama default; OpenAI-compatible, Anthropic and Gemini adapters behind policy. |
| Narrow access tokens | `Access/AccessTokens.cs` | Scopes: `read`, `tasks:create`, `work-items:run`, `mcp:invoke`. |
| MCP client, MCP gateway, agent wiki, schedules, kickoff document review | `Mcp`, `Gateway`, `Wiki`, `Schedules`, `Kickoff` | All shipped. |
| Additive schema upgrade with a `VACUUM INTO` backup | `AutonomixDb.EnsureCreatedAsync` | No migrations and **no schema version**. |

Known gaps, taken from `docs/18`: finding A (a BLOB reads as verified), finding B (newest evidence records can be removed unseen), squash and rebase merges leave dependents blocked, the evidence route scans the whole log, the map route returns every node, a damaged node cannot be edited (HTTP 500), real local-model runs and other browsers were NOT RUN, and there is no CI configuration in the repository.

## 2. Enhancement assessment matrix

Complexity: S is under 3 days, M is 3 to 10 days, L is over 10 days. Value is for the product as it stands. Backend, UI and DB columns say what changes.

| ID | Candidate | Class | Value | Cx | Backend | Frontend | Database | Depends on |
|---|---|---|---|---|---|---|---|---|
| ENH-001 | Evidence end anchor (detect removal of the newest records, and id reuse) | PARTIALLY IMPLEMENTED | High | M | Checkpoint writer in `EvidenceService`; verify compares | Evidence page shows anchor status | None if the anchor is a file; one small table otherwise | none |
| ENH-002 | Close finding A, and a repair path for damaged rows | PARTIALLY IMPLEMENTED | Med | S | Make the completion reader reject BLOBs; Owner-only repair route for a damaged node, dependency or blocker | Repair button on a node marked damaged | None | none |
| ENH-003 | Verified path for squash and rebase merges | NEW FEATURE | High | M | Platform computes the tree hash of the audited diff applied to the merge base and compares it with the merged commit; writes a new completion method | Map and Developer show the new method | None, if stored in the existing completion text and read strictly | **Owner decision** (docs/18 step 4) |
| ENH-004 | Auditor responsibility, separate from Developer, Reviewer and Owner | PARTIALLY IMPLEMENTED | High | M | A read-only `audit:read` scope; audit runs recorded with who and which model; Auditor cannot write, approve or decide | New Audit page, see section 7 | `AuditedBy`, `AuditModel` on audit records, or reuse `AuditJson` | ENH-001 |
| ENH-005 | Verifiable audit bundle (export of a node or work item) | NEW FEATURE | High | M | Export evidence, diff hash, verification, review, audit, chain segment and anchor as one file, with an offline verifier command | "Export for audit" on the Map detail panel | None | ENH-001 |
| ENH-006 | Map scale: subtree loading and an evidence index | PARTIALLY IMPLEMENTED | Med | M | Lazy children; index on the work item's node and on evidence links | Load on expand | Two indexes | none |
| ENH-007 | Local-model qualification harness | NEW FEATURE | High | M | A fixed set of tasks run against a chosen local model through the real agent loop; results stored | Results table per model and role | One table (model, suite, result, date) | none |
| ENH-008 | CI pipeline (build, tests, web build and tests) | NEW FEATURE | High | S | None | None | None | none |
| ENH-009 | Distributed locking for several instances | NOT RECOMMENDED | Low | L | | | | |
| ENH-010 | Single-instance guard on the data folder | NEW FEATURE | Med | S | Exclusive lock file at start; refuse a second host | None | None | none |
| ENH-011 | Notifications and webhooks | PARTIALLY IMPLEMENTED | Low | M | SignalR events already exist for tasks, approvals, evidence | Browser notification for approvals | None | none |
| ENH-012 | Editing the graph from the NEXORA Map | NOT RECOMMENDED | n/a | M | | | | |
| ENH-013 | Critical-path and timeline view | PARTIALLY IMPLEMENTED | Low | M | Derive from existing dependencies; there are no estimates | A layer in the dependency view | None | none |
| ENH-014 | Node change history | NEW FEATURE (not verified whether node edits already write evidence) | Med | M | Evidence records for node and dependency edits, a history route | History tab in node detail | None if evidence is used | ENH-001 |
| ENH-015 | Agents propose graph nodes from a reviewed Kickoff document | BLOCKED | Med | L | A proposal queue that reuses Approvals; the Owner applies | Review proposals in Approvals | Proposal table | **Owner decision** on whether agents may propose graph writes |
| ENH-016 | Reviewer disagreement view | PARTIALLY IMPLEMENTED | Low | S | Reviews are already collected per reviewer; add a comparison | Side-by-side verdicts | None | none |
| ENH-017 | Per-role model policy and the model recorded on every run | PARTIALLY IMPLEMENTED | Med | S | Pin Reviewer and Auditor to local models by default; write the model into evidence | Show the model on the Map's agent-run links | None | none |
| ENH-018 | Backup, restore and restore check | NEW FEATURE | High | M | A backup is only made before an upgrade today; add on-demand and scheduled snapshots and a restore dry run that verifies the chain | Settings page action | None | ENH-001 |
| ENH-019 | Schema version and a downgrade guard | NEW FEATURE | High | S | Store a version; an older build refuses to start on newer data | Message on refusal | One-row table | none |
| ENH-020 | Accessibility and cross-browser verification | NEW FEATURE (a test effort, not a feature) | Med | M | None | Fixes found by testing | None | none |

Counts: PARTIALLY IMPLEMENTED 8, NEW FEATURE 9, NOT RECOMMENDED 2, BLOCKED 1, ALREADY IMPLEMENTED 0 (the parts of these ideas that are already done are listed in section 1 and not repeated as candidates). ENH-003 is also waiting on a decision, and ENH-014 on a check, as marked.

### Why two are not recommended

- **ENH-009.** The architecture is one process on one SQLite file by design. Distributed locks would add infrastructure for a case the product does not target. ENH-010 makes the single-instance rule explicit and cheap instead.
- **ENH-012.** The Map being read-only is a property that was verified (docs/18, item 7) and is what lets an auditor trust it. Graph writes already exist in the Developer area and under the Owner's token. A second write surface would duplicate the workflow engine.

### Items that need checking before work starts

- ENH-014: whether `POST /projects/{id}/nodes`, `PUT /nodes/{id}` and dependency routes already append evidence. I did not read `TaskGraphEndpoints.cs` to find out.
- ENH-011: I did not open the web code to see what already surfaces approvals.
- ENH-016: I confirmed that reviews are stored per reviewer. I did not check how the Developer page shows them.

## 3. Prioritized backlog

| Rank | ID | Reason |
|---|---|---|
| 1 | ENH-001 | It closes the one open medium finding in the audit trail. Everything an auditor sees rests on it. |
| 2 | ENH-002 | Small; closes the other open finding and the HTTP 500 on damaged rows. |
| 3 | ENH-019 | Small; docs/18 already says rollback is unsafe once a SubFeature node exists, and nothing enforces it. |
| 4 | ENH-008 | Small; the suite has 646 tests and no automatic run. |
| 5 | ENH-010 | Small; the confirmation lock only holds inside one process. |
| 6 | ENH-005 | The most useful thing to hand an independent auditor. |
| 7 | ENH-004 | Delivers the Developer, Reviewer and Auditor separation as a role the platform can show. |
| 8 | ENH-007 | Reports say the real local-model runs were NOT RUN, and the live Developer success rate was 1 of 2. |
| 9 | ENH-003 | High value, but waits for the Owner's decision. |
| 10 | ENH-018 | Protects operational data. |
| 11 to 20 | ENH-017, 006, 014, 020, 011, 013, 016, 015, 009, 012 | In that order; 009 and 012 are not recommended. |

## 4. Recommended product roadmap

| Phase | Theme | Items |
|---|---|---|
| 1 | Trustworthy foundation | ENH-001, 002, 019, 008, 010 |
| 2 | Independent audit | ENH-005, 004, 017 |
| 3 | Dependable local AI | ENH-007, ENH-018 |
| 4 | Unblock and scale | ENH-003 (after decision), 006, 014 |
| 5 | Polish | ENH-020, 011, 013, 016; ENH-015 only after its decision |

## 5. Recommended next milestone: M1, Integrity foundation

**ENH-001, ENH-002, ENH-019, ENH-008 and ENH-010.** Five small to medium items, no new workflow engine, one new file or table.

Why this one, ahead of anything user-visible:

1. The Owner's own report (docs/18, step 2) lists finding B and finding A as the open decisions, and step 3 is an independent audit. An auditor should not be sent a log that cannot show its newest records were removed.
2. ENH-004, 005, 014 and 018 all rely on the chain being trustworthy, so they are cheaper and safer afterwards.
3. It adds no feature surface. Nothing in the Map changes, and the read-only property stays.
4. It is the only milestone that needs no Owner decision, apart from where the anchor lives (below).

**Decision needed for ENH-001.** The anchor must live where someone who can edit the database cannot also quietly edit it. A checkpoint file in the data folder detects partial tampering but not a person who changes both. Stronger: the Owner copies the latest checkpoint line off the machine (a command prints it). I recommend the file plus an export command, and saying plainly in the docs that it is tamper-evident against the database file, not against the whole data folder.

**Already known and not part of M1:** whether squash merges should have a verified path (ENH-003) stays with the Owner.

## 6. Technical architecture impact

- No new service, queue or workflow engine. Everything lands in the existing modules.
- ENH-001 touches `EvidenceService` only. ENH-004 adds an access scope and a role check in the same places the other scopes are checked. ENH-003 reuses the strict completion reader.
- The Map keeps its three GET routes. ENH-006 adds a children route, also GET.
- Local models stay the default. ENH-007 and ENH-017 make that measurable and recorded. Cloud providers stay behind `AllowCloud` and `CloudScopes`, and the Auditor and Reviewer are pinned local by default.
- Developer, Reviewer and Auditor remain three different capabilities: Developer writes in a worktree, Reviewer reads and advises, Auditor reads and reports, and only the Owner decides.

## 7. Database impact

| Item | Change |
|---|---|
| ENH-001 | A checkpoint file; or one table with (count, last id, hash, previous checkpoint hash) |
| ENH-004 | Optional audit-by and audit-model columns, nullable |
| ENH-006 | Two indexes |
| ENH-007 | One table |
| ENH-015 | One table (blocked) |
| ENH-019 | One single-row table |

All of this fits the existing rule: only nullable columns and new tables are added, with a backup first. Two cautions. Every nullable column added means an older build still opens the data, but the Map's SubFeature level already shows that older builds can fail on new values, so ENH-019 should land first. Reusing an evidence id after removal cannot be fixed by a column; the anchor in ENH-001 is what detects it.

## 8. API impact

New, all read-only unless marked:

| Route | For |
|---|---|
| `GET /api/evidence/anchor` | ENH-001 |
| `POST /api/nodes/{id}/repair` (Owner) | ENH-002 |
| `GET /api/nodes/{id}/export` | ENH-005 |
| `GET /api/audits`, `GET /api/audits/{workItemId}` | ENH-004 |
| `GET /api/projects/{id}/map/children?parent=` | ENH-006 |
| `GET /api/models/qualification`, `POST /api/models/qualification/run` (Owner) | ENH-007 |
| `POST /api/backup`, `GET /api/backup` (Owner) | ENH-018 |

Changed: `AccessScopes` gains `audit:read`. Completion method gains a value for ENH-003. Nothing existing is removed.

## 9. UI navigation proposal

The menu now has 16 flat entries. Group them without renaming existing paths, so bookmarks keep working:

| Group | Pages |
|---|---|
| Work | Dashboard, NEXORA Map, Developer, Kickoff |
| Agents | Agents, Teams, Chat, Schedules, Agent wiki |
| Integrations | MCP servers, MCP gateway |
| Governance | Approvals, Evidence, **Audit** (new, ENH-004), Access |
| System | Monitor, Settings (backup and model qualification live here) |

The Map gets two additions on its node detail panel only: "Export for audit" and, later, "History".

## 10. Dependencies and risks

| Risk | Effect | Handling |
|---|---|---|
| The anchor is only as strong as where it is kept | A person with the whole data folder can rewrite both | State the limit; offer the off-machine export |
| ENH-003 compares trees, and a squash that edits the diff would not match | False refusals | Fall back to Owner-attested, as now; never to verified |
| Auditor with a local model repeats the existing limit that a model's pass is only a claim | Over-trust | Keep "the model can only block"; the Auditor's value is the deterministic checks and the bundle |
| ENH-007 depends on hardware the Owner has | Results differ per machine | Record the model, host and date with each result |
| Older builds fail on new values | Unsafe rollback | ENH-019 first |
| Review fatigue: the fix cycle on the key store showed that fixes breed findings | M1 grows | Keep M1 to the five items and open it as a draft pull request |
| An unexplained test failure is on record (1 of 14 runs at `87e0714`) | CI may show it | Capture the test name in ENH-008 |

Dependencies: ENH-001 gates 004, 005, 014 and 018. ENH-019 should precede any later schema change. ENH-003 and ENH-015 wait on Owner decisions.

## 11. Implementation milestones

| Milestone | Scope | Done when |
|---|---|---|
| M1 Integrity foundation | ENH-001, 002, 019, 008, 010 | Acceptance below; draft pull request |
| M2 Independent audit | ENH-005, 004, 017 | An auditor token can read audit and the bundle and nothing else |
| M3 Dependable local AI | ENH-007, 018 | One real local model run is on record per role; a restore check passes |
| M4 Unblock and scale | ENH-003, 006, 014 | Squash merges have a verified path or a recorded decision not to |
| M5 Polish | ENH-020, 011, 013, 016 | Chosen by the Owner |

## 12. Acceptance criteria

**ENH-001.** Deleting the last 3 of 24 evidence records makes `GET /api/evidence/verify` fail and name the missing range. Reusing a removed id with a valid chain is detected. A chain from the old build verifies, and the first checkpoint is written without altering any record. A test removes the checkpoint writer and fails.

**ENH-002.** A BLOB holding `VerifiedMerge` reads as unrecognized and unlocks nothing (the test for finding A passes). An Owner repair of a damaged node returns 200, records an evidence entry, and the node reads normally afterwards. A read token cannot repair.

**ENH-019.** An older build started on newer data refuses and says why, without changing the file. A current build opens old data as before.

**ENH-008.** Every pull request builds, runs the backend suite and the web build and tests, and shows the result. The failing test name is kept when a run fails.

**ENH-010.** A second host on the same data folder exits with a clear message, and the first keeps running. The lock is released on exit and after a crash.

**ENH-004.** An `audit:read` token reads audit routes and gets 403 on everything else. It cannot start, approve, decide or write. Each audit records who ran it and which model. Accepting still needs the Owner.

**ENH-005.** The exported bundle verifies offline with a documented command, and fails if any record, hash or the anchor is edited.

**ENH-007.** One suite runs against a named local model for the Developer and Reviewer roles, stores the result with model and date, and does not use a cloud provider.

**ENH-003.** A squash merge of an audited diff is `Verified` only when the trees match, and otherwise stays Owner-attested; a test shows a changed squash does not unlock dependents.

**ENH-018.** A restore of the latest backup into an empty folder starts, passes the chain check and shows the same counts as the source.

## 13. What this assessment did not do

- It did not run the application, the tests or any model.
- It did not read every file; the three open checks in section 2 are real gaps in my reading.
- Value and complexity are my estimates from the code size and the docs, not measured.
- The 20 candidates are mine. They were not given by the Owner.
