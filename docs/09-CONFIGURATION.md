# Configuration

Settings are Owner configuration. Agents can read the effective values (`GET /api/settings`) but cannot change them, and `/api/settings` is read-only.

## Where settings come from

Standard ASP.NET Core layering, last wins:

1. `src/Autonomix.Api/appsettings.json` (defaults)
2. environment variables, with `__` as the section separator

```sh
export Autonomix__Ollama__DefaultModel="qwen2.5:14b"
export Autonomix__AllowedRepositoryRoots__0="/absolute/path/to/data/repos"
scripts/run.sh
```

`run.sh` sets `Autonomix__DataDir` itself from `--data` and the listen address from `--port`. Changes need a restart (`scripts/stop.sh`, then `scripts/run.sh`).

## Reference

```json
{
  "Urls": "http://127.0.0.1:5199",
  "Autonomix": {
    "DataDir": "",
    "Ollama": { "BaseUrl": "http://127.0.0.1:11434", "DefaultModel": "qwen2.5:7b", "NumCtx": 8192, "KeepAlive": "10m" },
    "AllowedRepositoryRoots": [],
    "RunProfiles": [ { "...": "see below" } ],
    "Engine": { "Concurrency": 1, "ApprovalTimeoutSeconds": 600, "MaxToolOutputChars": 12000, "MaxHistoryChars": 24000 }
  }
}
```

| Setting | Default | Meaning |
|---|---|---|
| `Urls` | `http://127.0.0.1:5199` | Listen address. A non-loopback address is refused at startup. |
| `DataDir` | empty, `run.sh` uses `./data` | Database, Owner token, workspaces, worktrees, run snapshots. Never mounted into a container. |
| `EvidenceCheckpointFlush` | `true` | Flush `evidence.checkpoint` to disk on every append (about 5 ms on a Mac, against 0.3 ms without). Off, a power loss can leave the file behind the database, which is allowed, or ahead of it, which looks like deleted records. |
| `Ollama.BaseUrl` | `http://127.0.0.1:11434` | Must be loopback, or startup fails. |
| `AllowCloud` | `false` | Master switch. Cloud providers are refused while it is off. |
| `ContainerListen` | `false` | Lets the API listen on all interfaces, but only inside a container. Used by the Docker image; publish the port on the host's loopback address only. |
| `CloudScopes` | `["document-review"]` | Purposes for which cloud providers are allowed while `AllowCloud` is off. Only `document-review` exists (Q3 amendment). |
| `Providers` | none | List of extra OpenAI-compatible providers (see below). |
| `DocumentReview` | drafter `@openai/gpt-5`, reviewer `@claude/claude-sonnet-5-5`, 3 rounds | Defaults for kickoff reviews; each review can override the models. Also `MaxDocuments` (20), `MaxDocumentChars` (60000), `MaxTotalChars` (200000). |
| `Ollama.DefaultModel` | `qwen2.5:7b` | Must support native tool calls. Names ending `:cloud` and remote-served models are refused. |
| `Ollama.NumCtx` | `8192` | Context window requested from Ollama. |
| `Ollama.KeepAlive` | `10m` | How long Ollama keeps the model loaded. |
| `AllowedRepositoryRoots` | `[]` | Repositories can only be registered strictly **inside** one of these folders (not the folder itself). Empty means none can be registered. Use disposable areas only. |
| `Engine.Concurrency` | `1` | Tasks running at once. MVP value is 1. |
| `Engine.ApprovalTimeoutSeconds` | `600` | How long an approval waits before it expires. |
| `Engine.MaxToolOutputChars` | `12000` | Cap on a tool result returned to the model. |
| `Engine.MaxHistoryChars` | `24000` | Cap on conversation history sent to the model. |
| `Mcp.Enabled` | `false` | Master switch for tools from MCP servers. Off: no MCP tool is listed, granted or run, and `/api/mcp/*` refuses every request. See [12-MCP.md](12-MCP.md). |
| `Mcp.MaxServers` | `20` | Most MCP servers that can be registered. |
| `Mcp.IdleStopSeconds` | `600` | An MCP server container with no call for this long is stopped. The next call starts it again. |
| `Mcp.StartTimeoutSeconds` | `30` | Time an MCP server gets to start and list its tools, for a review and before its first call. Separate from each tool's call limit. |
| `Wiki.Enabled` | `false` | Master switch for each agent's long-term wiki. Off: the wiki tools are not offered or run, no index is put in prompts, and the wiki API refuses. See [13-AGENT-WIKI.md](13-AGENT-WIKI.md). |
| `Wiki.MaxTotalChars` | `400000` | Budget for one agent's whole wiki (titles, summaries and content), in characters. |
| `Wiki.MaxPageChars` | `40000` | Most characters on one page. |
| `Wiki.MaxPages` | `400` | Most pages in one agent's wiki. |
| `Wiki.MaxIndexChars` | `6000` | The page index put in the agent's prompt is cut here; the agent can still search the rest. |
| `Wiki.KeepRevisions` | `10` | Earlier versions kept per page, for the Owner to view and restore. |
| `McpGateway.Enabled` | `false` | Master switch for the MCP gateway: local MCP clients calling agents you publish at `POST /mcp`. Off: `/mcp` answers 404 and nothing can be published. See [14-MCP-GATEWAY.md](14-MCP-GATEWAY.md). |
| `McpGateway.CallsPerMinutePerToken` | `30` | Requests one access token may make per minute. Over it: HTTP 429. |
| `McpGateway.MaxConcurrentCalls` | `2` | Gateway model calls running at once across all clients. |
| `McpGateway.CallTimeoutSeconds` | `60` | Time a gateway model call may take. |
| `McpGateway.MaxRequestBytes` | `65536` | Largest request body. |
| `McpGateway.MaxOutputChars` | `8000` | Gateway answers are cut here. |
| `McpGateway.MaxPublished` | `20` | Most agents that can be published. |
| `Backup.EveryHours` | `0` | Make a backup when the newest one is this many hours old. `0`: only when you ask. See [Backup and restore](#backup-and-restore). |
| `Backup.Folder` | empty | Where backups are written, a full path, best on another disk and never inside a repository. Empty: `backups` in the data folder. |
| `Review.RequireLocalModel` | `true` | An agent with the Reviewer role runs on a local model only, fallbacks included. `false` lets it use a cloud provider, which still needs `AllowCloud`. |
| `Audit.Required` | `true` | Accepting a work item needs a passed local audit of its current diff. See [15-PRE-MERGE-AUDIT.md](15-PRE-MERGE-AUDIT.md). |
| `Audit.Model` | empty | Model for the audit's security review. Empty: `Ollama.DefaultModel`. Must be local, fallbacks included; no setting lifts that. |
| `Audit.MaxDiffChars` | `60000` | Larger diffs fail the security review. |
| `Audit.TimeoutSeconds` | `300` | Time the security review may take. |

Per-agent limits (`maxIterations`, `maxToolCalls`, `maxDurationSeconds`, `toolTimeoutSeconds`) are set on the agent, see [08-API-REFERENCE.md](08-API-REFERENCE.md).

## Providers

```json
"Autonomix": {
  "AllowCloud": false,
  "Providers": [
    { "Name": "lmstudio", "BaseUrl": "http://127.0.0.1:1234/v1" },
    { "Name": "openai", "BaseUrl": "https://api.openai.com/v1", "Cloud": true, "ApiKeyEnv": "OPENAI_API_KEY", "Fallback": "@lmstudio/qwen2.5-7b-instruct" }
  ]
}
```

`Kind` is `openai` (default: OpenAI-style chat completions, which also covers LM Studio, vLLM, llama.cpp and Ollama's `/v1`), `anthropic` or `gemini`. For the last two, `BaseUrl` can be left out and the vendor's address is used. Example cloud entries, each needing `AllowCloud: true`:

```json
{ "Name": "claude", "Kind": "anthropic", "Cloud": true, "ApiKeyEnv": "ANTHROPIC_API_KEY" },
{ "Name": "gemini", "Kind": "gemini", "Cloud": true, "ApiKeyEnv": "GEMINI_API_KEY" }
```

For `openai`, `OmitTemperature: true` leaves out `temperature`, which reasoning models such as gpt-5 refuse. For `anthropic`, `MaxOutputTokens` (default 4096, which every Claude model accepts) sets the reply limit; raise it only if your model allows more. A reply that reaches any provider's limit is reported as an error and does not trigger failover.

Use the vendor's own model id after the slash, for example `@claude/<model id>`. Keys are sent in request headers, never in URLs.

An agent selects one with its model, for example `@lmstudio/qwen2.5-7b-instruct`. A plain name such as `qwen2.5:7b` still means Ollama. `Fallback` is tried when the provider is unreachable or returns an error. Keys come from the named environment variable. Rules: [04-SECURITY-MODEL.md](04-SECURITY-MODEL.md).

## Run profiles

A run profile is the only way an agent can execute anything. The Owner fixes the image, command and limits; the agent supplies just a profile id, so it cannot influence what runs.

```json
{
  "Id": "python-unittest",
  "Description": "Runs the repository's unittest suite with no network access.",
  "Image": "python:3.13-alpine",
  "ImageId": "",
  "Command": [ "python", "-m", "unittest", "discover", "-s", "tests", "-t", ".", "-v" ],
  "TimeoutSeconds": 120,
  "MemoryMb": 512,
  "Cpus": 1.0,
  "PidsLimit": 128,
  "Network": "none",
  "RequiresApproval": false,
  "Env": {}
}
```

| Field | Meaning |
|---|---|
| `Id` | what agents and projects refer to (`verifyProfile`, grants) |
| `Image` | local image reference. It is **never pulled** at run time; `docker pull` it first. |
| `ImageId` | if set, the image id must match exactly or the run is refused. Empty means unpinned. |
| `Command` | fixed argument list, no shell |
| `TimeoutSeconds`, `MemoryMb`, `Cpus`, `PidsLimit` | container limits; the container is killed on timeout |
| `Network` | only `none` is supported |
| `RequiresApproval` | every run of this profile waits for an Owner decision |
| `Env` | the container's entire environment. Host variables are never forwarded. |

### Pin an image

Without `ImageId`, a replaced local image with the same name would run. To pin:

```sh
docker image inspect python:3.13-alpine --format '{{.Id}}'
```

Put the printed `sha256:…` value in `ImageId`.

### Add a profile

Add another object to `RunProfiles` in `appsettings.json` (arrays are awkward to set through environment variables), restart, then grant the id to an agent (`grants.runProfiles`) and, for a project, use it as `verifyProfile`. The test-result parser currently understands Python `unittest` output; other runners will not produce the counts that verification requires, so verification would fail ("no tests ran").

## Data folder

| Item | Notes |
|---|---|
| SQLite database | tasks, messages, agents, projects, work items, approvals, evidence |
| `owner-token` | random, mode 600. Delete it and restart to issue a new one. |
| `repos/` | where `--demo` puts the disposable demo repository |
| worktrees, snapshots | created per work item and per verification run |
| `api.log`, `api.pid` | written by `run.sh` |
| `backups/` | backups, unless `Backup.Folder` names another place |

The folder is git-ignored. Back it up if you want to keep history; it can contain repository contents and conversation text.

### Backup and restore

**Settings → Backup → Back up now**, or `POST /api/backup`, with the Owner token. It works while Autonomix runs: other writes wait until the database is copied (a write that waits longer than 30 seconds fails, which only a very large database can cause). A backup is a folder `backup-<UTC time>-<id>`:

| File | Holds |
|---|---|
| `autonomix.db` | the whole database, copied with `VACUUM INTO` |
| `evidence.checkpoint`, `evidence.highwater` | the two evidence files, of the same moment as the database |
| `manifest.json` | the time, the size and SHA-256 of each file, the end of the evidence log, and the rows of every table in the source at that moment |

It is written as `.partial-backup-…` and renamed when it is complete and has passed its own check. If the program stops in the middle, the `.partial-` folder stays, is listed in Settings, and is not a backup. **Nothing is removed automatically**, neither old backups nor unfinished ones: watch the disk, above all with `Backup.EveryHours`. If the evidence check already fails, the backup is still made, but it is marked and does not pass. Without a usable checkpoint, high-water file or evidence tail, none is made.

Settings warns when the backup folder is on the same disk as the data, and also when that cannot be told. Only Linux names the disks behind a folder, so on macOS and Windows, and for a network folder, the warning stays. In a virtual machine two disks may still be one disk of the host.

**Not in a backup:** the Owner token (`owner-token`), provider keys (`provider-keys.json`, `secrets.key`), `owner-config.json`, `appsettings.json` and environment variables, your repositories, worktrees, workspaces and run snapshots, and container images. A work item that was open needs its worktree, so it cannot simply go on after a restore on another machine. A backup is not encrypted and holds conversations and code excerpts. The hashes of access tokens are in it, their secrets are not.

Check one, without touching the data in use:

```sh
dotnet Autonomix.Api.dll --check-backup /path/to/backup-20261230-101500-ab12cd
```

It restores the backup into a new temporary folder, which it removes again, and there checks the files against the manifest, the database itself, the evidence chain with its checkpoint, and the rows of every table against the source's. Exit code 0: passed. 1: failed. 2: not carried out (not a backup, a newer format, no space). It shows that the backup is whole, not that nobody rewrote all of it: for that, compare the restored log with a checkpoint kept elsewhere (`--verify-checkpoint`).

To restore: stop Autonomix, make sure `--check-backup` passes, and copy `autonomix.db`, `evidence.checkpoint` and `evidence.highwater` into an **empty** folder. Start with `Autonomix:DataDir` set to it. A new Owner token is made. Enter provider keys and settings again. Access tokens revoked after the backup was made are active again: revoke them once more. Keep the old data folder until you are sure.

### Upgrading and rolling back

At start, a database from an older version goes through numbered upgrade steps (see [07-ARCHITECTURE.md](07-ARCHITECTURE.md)). Before each step the database is copied to `autonomix.db.before-upgrade-v<from>-<time>`, where `<from>` is the schema version the copy has. A copy named `...before-upgrade-v<from>.attempt` is a step that has not succeeded yet. Go by the version in the name and the file's time. A database from a newer build is refused (exit code 4) and a failed step exits with code 5 and changes nothing.

This version also identifies a change by a hash of a patch with full object ids. A work item verified, reviewed or audited by an earlier version, and not yet decided, has a hash that no longer matches: verify it again (then review and audit) before accepting it.

There are two ways back to the previous version:

1. **Keep the data.** Stop Autonomix and start the previous version on the same database. It ignores the added tables and columns.
2. **Restore.** Follow [Restoring a before-upgrade copy](#restoring-a-before-upgrade-copy-and-the-evidence-checkpoint) below, in that order: besides the database it moves `evidence.checkpoint` and `evidence.highwater` aside. Everything recorded after the upgrade is lost.

### Restoring a before-upgrade copy (and the evidence checkpoint)

The evidence checkpoint (`evidence.checkpoint`, see [04-SECURITY-MODEL.md](04-SECURITY-MODEL.md)) remembers the end of the evidence log, and `evidence.highwater` remembers the highest evidence id ever issued, so an id is never used twice. A restored copy has an older, shorter log, so with either newer file still in place the evidence check fails for good (a latched failure, or a gap in the ids). Restore in this order:

1. Stop Autonomix.
2. Put the copy in place as `autonomix.db`.
3. Delete the old `autonomix.db-wal` and `autonomix.db-shm`.
4. Move **both** `evidence.checkpoint` and `evidence.highwater` aside (out of the data folder, or rename them). Keep them; do not delete them. They are the record of what the log held before the restore. If you leave `evidence.highwater` in place, the start of a copy older than schema version 2 stops before it changes anything, exits with code 5 and names the files to move; the app never deletes or lowers either file itself.
   **If the copy has a folder next to it** (`autonomix.db.before-upgrade-v<from>-<time>.evidence`, made by upgrades from this version on, always for a copy of schema version 2), put the files from that folder into the data folder instead, as `evidence.checkpoint` and `evidence.highwater`: they are the ones that matched that copy. From schema version 2 on a missing checkpoint is not recreated, so a version 2 copy needs them. For older copies (no folder) the files stay aside and the next start takes a new baseline.
5. Start the version that matches the copy. If it is this build (or a newer one), the next start takes a new baseline from the restored log, and the first new record creates a fresh `evidence.highwater`.

**Revoked access tokens come back with a restore.** Revocation is stored in the database (`RevokedAt`), so a copy made before a revoke has the token active again. After a restore, open Access tokens and revoke again any token you had revoked since the copy was made.

The database tail (`EvidenceTail`, schema version 3) lives in the database file, so it comes back with the restored copy and needs no step. A restored version 2 copy (`before-upgrade-v2-...`) gets its tail when it is upgraded again; if `evidence.highwater` is still in the folder and above its log, it is not upgraded and the message names the files to move.

**Everything written after the copy was made is lost**, including the evidence records, work items and decisions. A baseline taken this way cannot rule out records removed before it, and the check says so. Builds from before the checkpoint existed ignore the file.

## Owner-managed settings (repository roots and workspace)

Repository access and workspace behaviour can be edited by the Owner at **Settings** (`/settings`), or through the Owner-only API ([08](08-API-REFERENCE.md#owner-configuration-owner-token-only)). Only these keys are editable: `AllowedRepositoryRoots`, `Workspace:DefaultRoot`, `Workspace:Strategy`, `Workspace:ExecutionMode`. Everything else stays in appsettings or the environment.

**Precedence, highest first** (deterministic, per key):

1. Environment variable or command-line argument (`Autonomix__AllowedRepositoryRoots__0=...`). The page shows **Environment Override**, the field is locked, and the server refuses to save a different value.
2. The Owner's saved file, `<data>/owner-config.json` (mode 600, written atomically, previous copy kept as `owner-config.json.prev`).
3. `appsettings.json`.
4. Built-in default (`<data>/repos` for the root; `DisposableClone`; `ControlledDevelopment`).

The web application never changes environment variables and never edits `appsettings.json`.

**Restart.** A saved change is applied when Autonomix starts. Until then the page shows **Pending Restart** and the *in force now* value stays the old one. There is no hot reload: the roots are read by the running services, and a reload that changes access mid-run was judged not safe, so `POST /api/settings/configuration/reload` does not exist.

**Badges:** *Saved* (in the Owner's file), *Pending Restart*, *Validation Failed*, *Environment Override*, *Active* (the running value).

**Safety at startup.** A saved root that fails the path rules (for example it has become a symbolic link) is ignored and reported under *Configuration status*; a damaged file is ignored (the `.prev` copy is tried first). Startup never fails because of this file.

**Workspace values.** `Workspace:DefaultRoot` must be a repository root or inside one. `Strategy` has one value (`DisposableClone`) and `ExecutionMode` one (`ControlledDevelopment`); other values are refused rather than accepted and ignored.
