# UI tour

Every page of the web UI, as it looks with the demo data (`scripts/demo.sh`). Each page has its own address, so the paths below can be bookmarked or opened in a new tab. A new tab asks for the Owner token first, then opens the address.

Screenshots: 1440×900, taken from a demo instance with `scripts/screenshots.mjs`. To refresh them after a UI change, see [Updating the screenshots](#updating-the-screenshots).

## Sign in

![Sign-in page](screenshots/00-sign-in.png)

Paste the Owner token. `scripts/run.sh` copies it to the clipboard on macOS; otherwise it is the file `data/owner-token`. It stays in that browser tab only and never appears in a URL. Access tokens (`amx_pat_…`) are refused here: they are for scripts.

## Operations

### Dashboard: `/dashboard`

![Dashboard](screenshots/01-dashboard.png)

- **Needs attention:** the model provider, the evidence chain and anything waiting for you. It also warns when a team's reviewers share the developer's model.
- **Counters:** what is waiting for you, what is running, the success rate, the average task time and refused tool calls, for the chosen period (`?period=24h|7d|30d`).
- **Pipeline board:** every work item. Drag a card to the next column to run that step (start, verify, review, decide). Column colours mark the stage; card colours mark the team.

Clicking a card opens it (`?item=<id>`): a timeline of each step, with its model, time and result, and the moves allowed from here.

![Work item details on the dashboard](screenshots/02-dashboard-work-item.png)

### Monitor: `/monitor`

![Team monitor](screenshots/03-monitor.png)

Live view of each agent (idle or busy, its last 24 hours) and of each work item's chain: verify, then reviewers, then you.

## Build

### Agents: `/agents`, `/agents/<id>`

![Agents](screenshots/04-agents.png)

The palette lists local models, tools and run profiles; drag one onto an agent to grant it. The server checks every change, so a Reviewer can never hold a write or run tool. ✋ marks a tool that needs your approval on every call. **Test tool calls** checks that the agent's model makes real tool calls.

![Agent editor](screenshots/05-agent-editor.png)

### Teams: `/teams`, `/teams/<id>`, `/teams?view=diagram`

![Teams as cards](screenshots/06-teams.png)

A team is a saved line-up: one developer, then the platform's verification, then each reviewer in order, then you. The two platform steps cannot be removed. Warnings show when agents share a model.

**Diagrams** draws how each team runs, using only its real configuration: each step's model, its granted tools (grouped by read, write, run and verdict) and the data it can reach.

![Teams as diagrams](screenshots/07-teams-diagram.png)

The designer: drag agents from the palette onto the Developer slot or between reviewers. The diagram below it updates as you go.

![Team designer](screenshots/08-team-designer.png)

### Schedules: `/schedules`

![Schedules](screenshots/09-schedules.png)

Send a prompt to a General agent every N minutes (minimum 5). Each run gets its own empty sandbox with no write access.

### MCP servers: `/mcp-servers` (off by default)

![MCP servers](screenshots/10-mcp-servers.png)

Tools from MCP servers, run as local containers with no network. Nothing reaches an agent until you review and approve the exact tool list. See [12-MCP.md](12-MCP.md).

### MCP gateway: `/mcp-gateway` (off by default)

![MCP gateway](screenshots/11-mcp-gateway.png)

Lets local MCP clients (a Roblox Studio plugin, Claude Desktop, scripts) call agents you publish. Those calls get answers only: no tools. See [14-MCP-GATEWAY.md](14-MCP-GATEWAY.md).

### Agent wiki: `/agent-wiki` (off by default)

![Agent wiki](screenshots/12-agent-wiki.png)

Each agent's long-term memory: a small wiki of Markdown pages with a size budget. See [13-AGENT-WIKI.md](13-AGENT-WIKI.md).

## Work

### Chat: `/chat`, `/chat/<session>`

![Chat](screenshots/13-chat.png)

Talk to an agent in a sandbox workspace. Tool calls and their results appear inline; files the agent writes are listed under Artifacts. Repository work belongs in Developer.

### Developer: `/developer`, `/developer/<id>`, `/developer/new`

![Developer](screenshots/14-developer.png)

Projects and work items. The Developer agent works in its own git worktree and branch. The platform runs the tests itself and shows the diff. Nothing is committed, pushed or merged: you decide. The full flow is in [10-DEVELOPER-WORKFLOW.md](10-DEVELOPER-WORKFLOW.md).

### Kickoff: `/kickoff`, `/kickoff/new`, `/kickoff/<id>`

![Kickoff reviews](screenshots/15-kickoff.png)

Document review before a project starts:
1. A drafter model writes or completes the documents.
2. A reviewer model lists the questions a team needs answered.
3. Every "answered" must quote text that really is in the documents.

Gaps the drafter can fix go back to it automatically; questions only you can decide come to you.

![New kickoff review](screenshots/16-kickoff-new.png)

Start from a brief, from documents you already have (paste or upload), or both. The page says which providers will receive the text. This is the only feature allowed to use cloud models (Owner decision Q3 amendment): add the keys under Access & keys.

![A kickoff review waiting for the Owner](screenshots/17-kickoff-review.png)

The review page has:
- the progress bar and your open decisions;
- the documents, with a comparison between versions;
- the question list, filtered by Answered, Gaps or Yours.

When it is ready you approve it and export one Markdown file. Rules and limits are in [04-SECURITY-MODEL.md](04-SECURITY-MODEL.md#document-review-before-kickoff-added-2026-12-02-owner-decision-q3-amendment).

## Governance

### Approvals: `/approvals`

![Approvals](screenshots/18-approvals.png)

A tool call that needs approval waits here with its exact arguments. An approval covers that one action, once; anything different asks again.

### Evidence: `/evidence`, `/evidence?task=<id>`

![Evidence](screenshots/19-evidence.png)

The hash-chained log of what happened:
- **Claimed:** an agent said it.
- **Observed:** the platform saw it.
- **Executed:** the platform ran it.
- **Verified:** the platform checked it.

The badge shows whether the chain is intact.

### Audit: `/audit`, `/audit/<work item id>`

The newest local audit of each work item, with who asked for it, the model, the result and each check. Opening one also lists its earlier audits from the evidence. The page only reads: running an audit and accepting are on the Developer page.

### Access & keys: `/access`

![Access and keys](screenshots/20-access.png)

Access tokens let scripts use the API with limited scopes. Provider API keys are stored encrypted in the data folder. Both are write-only: a secret is shown once and never again. See [04-SECURITY-MODEL.md](04-SECURITY-MODEL.md).

## Settings: `/settings`

![Settings](screenshots/21-settings.png)

Read-only view of the Owner's configuration: data folder, model provider, providers and the cloud rule, allowed repository roots, run profiles and engine limits. **Back up now** makes a backup, warns unless the backups are known to be on another disk, and lists the ones there are ([how to check and restore one](09-CONFIGURATION.md#backup-and-restore)). Change the rest in `appsettings.json` or environment variables: [09-CONFIGURATION.md](09-CONFIGURATION.md).

## Updating the screenshots

Run against a demo instance, never one holding real work, because the pictures show whatever data is there:

```sh
scripts/demo.sh                                  # demo instance on port 5200 with sample data
npm install --no-save puppeteer-core             # once
AUTONOMIX_URL=http://127.0.0.1:5200 AUTONOMIX_TOKEN_FILE=data-demo/owner-token \
  node scripts/screenshots.mjs docs/screenshots
```

Set `CHROME` if Chrome is not at its default macOS path. Look at every picture before committing it.
