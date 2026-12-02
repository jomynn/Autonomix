# Autonomix

A local-first agent platform. You describe a task, an agent works on it with a small set of tools, and **the platform, not the agent, decides what is allowed and what counts as done**. Everything runs on your machine: local models through Ollama, agent-run code inside locked-down Docker containers, one SQLite database.

> **Status: MVP, self-reviewed.** It has been exercised on disposable repositories only. It has had no independent security review. The web UI has been checked with scripted headless-Chrome sessions, not by outside users. Read [docs/04-SECURITY-MODEL.md](docs/04-SECURITY-MODEL.md) before pointing it at anything valuable.

![Autonomix dashboard](docs/screenshots/01-dashboard.png)

Every page, with screenshots: [docs/16-UI-TOUR.md](docs/16-UI-TOUR.md).

## What it does

- **Agents with enforced permissions.** Three roles (General, Developer, Reviewer). Every tool call goes through one policy engine: role ceiling, grants, workspace roots, path rules, run-profile grant, approval requirement.
- **Bounded developer workflow.** A Developer agent edits a git worktree on its own branch. The platform runs the tests in a container, a read-only Reviewer agent inspects the diff, and the result waits for the Owner to accept. Agents never commit, push or merge.
- **Action-bound approvals.** An approval is a SHA-256 over task, workspace, tool and arguments. Single use, expiring, and decidable only through the Owner API.
- **Evidence log.** Hash-chained, append-only records marked Claimed / Observed / Executed / Verified, with credential-shaped values redacted.
- **Local only.** Loopback API, Owner-token auth, Ollama on loopback by default; other OpenAI-compatible providers via config; cloud providers are off unless the Owner enables them.

## Requirements

| Tool | Why |
|---|---|
| .NET 10 SDK | API, platform and tests |
| Node.js + npm | builds the web UI on first run |
| [Ollama](https://ollama.com) with `qwen2.5:7b` | the model (`qwen2.5:14b` also works) |
| Docker | runs tests for agent-written code |
| macOS or Linux | file modes and process control use Unix APIs |

## Quick start

```sh
git clone https://github.com/jomynn/Autonomix.git
cd Autonomix
ollama pull qwen2.5:7b
scripts/run.sh --demo
```

`run.sh` checks your machine, builds the UI and API on first run, starts the server on `http://127.0.0.1:5199`, creates a disposable demo repository (`--demo`), and opens the dashboard. On macOS the Owner token is copied to your clipboard; paste it into the sign-in box. Elsewhere the token is in `data/owner-token`. Stop with `scripts/stop.sh`.

Full walkthrough, including a first developer run: [docs/06-GETTING-STARTED.md](docs/06-GETTING-STARTED.md).

**Docker:** `docker compose up -d --build` runs Autonomix plus Ollama. Agent test runs are not available there. See [docs/11-DOCKER.md](docs/11-DOCKER.md).

## Tests

```sh
dotnet test
```

The suite includes real git and real Docker tests, so Docker must be running. The web UI type-checks with `cd web && npm run typecheck`.

## Repository layout

```
src/Autonomix.Platform   agent runtime, policy, approvals, evidence, tools, providers, execution, workspaces, persistence
src/Autonomix.Developer  projects, git worktrees, work items, verification, reviewer tools
src/Autonomix.Api        ASP.NET Core host: REST, SignalR hub, security middleware, serves the UI
web/                     React + Vite dashboard
tests/Autonomix.Tests    unit, integration, adversarial and container tests
scripts/                 run.sh, stop.sh, demo.sh, make-disposable-repo.sh, screenshots.mjs
spikes/                  Ollama tool-calling spike
docs/                    documentation (index below)
```

## Documentation

| Doc | Contents |
|---|---|
| [docs/06-GETTING-STARTED.md](docs/06-GETTING-STARTED.md) | install, run, first chat task, first developer run |
| [docs/16-UI-TOUR.md](docs/16-UI-TOUR.md) | every page of the web UI, with screenshots |
| [docs/07-ARCHITECTURE.md](docs/07-ARCHITECTURE.md) | modules, task lifecycle, policy order, data and events |
| [docs/08-API-REFERENCE.md](docs/08-API-REFERENCE.md) | every REST endpoint, auth, SignalR events |
| [docs/09-CONFIGURATION.md](docs/09-CONFIGURATION.md) | settings, run profiles, data folder |
| [docs/10-DEVELOPER-WORKFLOW.md](docs/10-DEVELOPER-WORKFLOW.md) | work item states, verification, review, Owner decision |
| [docs/11-DOCKER.md](docs/11-DOCKER.md) | run with Docker Compose, what is and is not available |
| [docs/04-SECURITY-MODEL.md](docs/04-SECURITY-MODEL.md) | what is trusted, each control, residual risks |
| [docs/05-DEFINITION-OF-DONE-REPORT.md](docs/05-DEFINITION-OF-DONE-REPORT.md) | status against the specification |
| [docs/README.md](docs/README.md) | full index including the design-history documents |

## Limits to know about

- One task at a time. One local model. Python `unittest` is the only run profile shipped.
- Containers share the host kernel. Image pinning exists but is off by default.
- Verification shows that tests pass, not that the tests are good.
- Reviewer and Developer use the same model family, so independence is of permissions, not judgement.

## License

[MIT](LICENSE)
