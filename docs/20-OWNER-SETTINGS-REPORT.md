# Owner-managed Settings: acceptance report (2026-12-17)

Branch `feature/owner-settings` (worktree `Autonomix-settings`), local only, not pushed.

## Assessment before the change
Settings was read-only (`GET /api/settings`). `AllowedRepositoryRoots` came from appsettings or environment and was resolved once at startup; `GitService` enforced it when a project was registered, `PathGuard` confined agent paths. Evidence, the Owner token and the access-token scope gate (`Security.RequiredScope`) already existed and were reused.

## What was built
- `Config/PathRules.cs`: server-side path rules. `Config/OwnerConfigService.cs`: saved file, precedence, validation, atomic save, revision check, evidence.
- `Developer/WorkspaceManager.cs` + `GitService` additions (`ValidateSourceAsync`, `CloneAsync`, `FingerprintAsync`): disposable-clone registration.
- `Api/SettingsEndpoints.cs`; `Security.cs` makes those routes Owner-only; `ApiApp.cs` applies precedence at startup.
- Web: `pages/OwnerConfig.tsx` (repository access, workspace, status, project registration) in `Settings.tsx`.
- Docs 04, 08, 09, 10 updated. Screenshots: `docs/screenshots/22-settings-owner.png`, `23-settings-project-registered.png`.

## Results
Commands (dotnet needs the sandbox off on /Volumes/External):
`dotnet test tests/Autonomix.Tests --artifacts-path <scratch>` → **Passed 702, Failed 0** (690 before the code-review fixes) (includes the whole earlier suite, Docker tests too).
New tests: `OwnerSettingsTests.cs` (authorization, persistence/restart, invalid, failed save, concurrency, override, evidence, damaged file, path security) and `WorkspaceManagerTests.cs` (isolation, baseline, source unchanged, no overwrite, worktree confinement, cleanup).
`cd web && npm run build` (tsc + vite) passes. `npm test` (web) cannot run here: Node 20 cannot load `.ts` test files; it fails identically on `map.test.ts`, which this change does not touch. NOT VERIFIED.
End-to-end: the real app was started on a temporary data folder and driven through the UI in Chrome (save roots, confirm, restart banner, check and register a disposable stand-in source). Source HEAD and status unchanged, clone at the same commit with no remote, evidence holds `owner_config.changed` and `project_registered_from_source`.

| # | Criterion | Result |
|---|---|---|
| 1 | Owner edits settings at /settings | PASS (UI driven) |
| 2 | Persist across restart | PASS (test, restart in-process) |
| 3 | Environment overrides correct | PASS (command-line override; real environment variables use the same code path but were not set in a test) |
| 4 | Unauthorized callers cannot mutate | PASS (401 anonymous/wrong token, 403 token with all scopes) |
| 5 | Server-side path validation | PASS |
| 6 | Atomic and recoverable | PASS (read-only data folder forces a failed save; previous file intact) |
| 7 | Evidence of changes | PASS |
| 8 | Source and workspace separated | PASS |
| 9 | Disposable workspace registration | PASS (stand-in repository) |
| 10 | Agent permissions enforced | PASS (existing tests unchanged and green; new worktree test) |
| 11 | Developer workflow continues | PASS (existing suite) |
| 12-13 | Existing and new tests | PASS (690/0) |
| 14 | Docs match | PASS, as far as reviewed by the author only |
| – | Reload endpoint | NOT BUILT by design (restart required) |
| – | Real ThaiLabHub.LIMS registration | NOT VERIFIED: not authorised; never touched |
| – | Independent audit | NOT DONE; ready for one |

## Known limitations
- Changes apply after restart; no hot reload. Only one strategy and one mode exist.
- Unix paths only (macOS/Linux). `Directory` writability probe creates and deletes one file in each folder it checks.
- The write-probe and free-space checks run on validate, so validating a root briefly touches it.
- Removing a root that holds a registered clone warns but does not block.
- Saving a project source bumps the config revision, so an open Settings tab must reload before its next save (409 `revision_conflict`).
- A source with uncommitted work is cloned at the commit only (reported as a warning).

## Owner: configuring ThaiLabHub.LIMS
1. Settings → Repository access: keep `/Volumes/External/Autonomix/data/repos`; Workspace: default root the same, Disposable Clone, Controlled Development. Save only if you change something, then restart.
2. Register a project: name `ThaiLabHub.LIMS`, source `/Volumes/External/Workspace/ThaiLabHub.LIMS`, pick a verification profile, write roots (for example `src, tests`). Press **Check**, read every step, tick the confirmation, press **Create clone and register**.
3. The source must stay outside `data/repos`. Commit or stash work in the source first: only commits are cloned.

## Code review of PR #31 (fixed in the follow-up commit)
Eight findings, all fixed: partial registration now reported as `registered-incomplete` (clone kept, duplicate project refused); changes compared by real location; cleanup catches `UnauthorizedAccessException`; a failed clone leaves no folder; existing-clone check also requires the base branch, HEAD at the baseline and rejects relative remotes to the source; workspace path removed from the read-scope `/api/settings`; write roots are now suggestions pre-filled on the Developer page (no longer described as "permitted"); no hard-coded project name. Tests added for each.

## Second code review of PR #31
Nine findings. Eight fixed: no phantom changes under an environment override (the page seeds from the effective value and omits overridden fields); registering a project no longer bumps the settings revision; a failed save restores only a backup it made itself (not covered by a test, because a failing evidence write cannot be injected); every failure after the clone or project is made is reported or cleaned up, including cancellation; folder-creation and write errors give a clear 500 `save_failed`; a dangling symbolic link is refused as a root; a workspace-only proposal is checked against the saved roots; `.prev` is created with mode 600. One finding was not a defect: `git status` on the source already runs with `GIT_OPTIONAL_LOCKS=0`, and a test shows the source's `.git/index` is byte-identical after registration.

## Third code review of PR #31
Seven findings; two (cleanup catch, override diff) and the revision-bump cause of a third were already fixed in the pushed code. Fixed now: a damaged config file is set aside as `.damaged` instead of replacing the last good `.prev`; a rolled-back save removes the folders it created; a full or read-only root already in force is a warning and no longer blocks an unrelated edit; a saved default workspace root outside the roots now in force is ignored at startup and reported; the page reloads on a revision conflict. Not tested on its own: the warning for a root already in force.

## Fourth code review of PR #31
Eight findings; three (cleanup catch, revision bump, backup restore) and the `git status` claim were already fixed or disproved (the source's `.git/index` is byte-identical in a test). Fixed: changing the roots without a workspace is refused when the default workspace root would fall outside them; the override check compares real locations, so an equivalent spelling is not a change; the base branch must be a local branch (not a tag or remote-tracking name); a malformed or failing registration request returns a step report and unexpected errors are logged.
