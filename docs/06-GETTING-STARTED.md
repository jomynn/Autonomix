# Getting started

## 1. Prerequisites

- macOS or Linux
- .NET 10 SDK (`dotnet --version`)
- Node.js and npm (only to build the UI)
- Docker, running (`docker version`)
- Ollama, running on `127.0.0.1:11434`, with a model that supports native tool calls:

```sh
ollama pull qwen2.5:7b      # default; qwen2.5:14b also passed the tool-call spike
```

Models without native tool calls (for example `qwen2.5-coder:7b`) do not work. See [03-WP0-SPIKE-AND-DECISIONS.md](03-WP0-SPIKE-AND-DECISIONS.md). Cloud models (names ending `:cloud`) are refused by design.

The default run profile uses the image `python:3.13-alpine`. Platform never pulls images at run time, so pull it once:

```sh
docker pull python:3.13-alpine
```

## 2. Start

```sh
scripts/run.sh --demo
```

| Option | Effect |
|---|---|
| `--demo` | also create the disposable demo repository `data/repos/calc-demo` if missing |
| `--no-open` | do not open a browser; the URL is printed |
| `--data DIR` | data folder (default `./data`, ignored by git) |
| `--port N` | port (default `5199`) |

The script checks for Ollama and Docker, builds the UI (first run) and the API, starts the server in the background, and writes its log to `data/api.log`. Stop it with `scripts/stop.sh`.

## 3. Sign in

The Owner token is a random value stored in `data/owner-token` (mode 600). On macOS `run.sh` copies it to the clipboard. Paste it into the sign-in box. The UI keeps it in `sessionStorage` for the tab; it is never in the page or a URL.

For API calls, send it as a header:

```sh
TOKEN=$(cat data/owner-token)
curl -s -H "Authorization: Bearer $TOKEN" http://127.0.0.1:5199/api/status
```

What each page does, with screenshots: [16-UI-TOUR.md](16-UI-TOUR.md).

## 4. First chat task (sandbox)

A chat task runs a General agent in a scratch sandbox workspace. No repository is touched.

```sh
H="Authorization: Bearer $TOKEN"; U=http://127.0.0.1:5199/api
WS=$(curl -s -H "$H" -H 'Content-Type: application/json' -d '{"name":"scratch"}' $U/workspaces)   # note the workspace id
AGENT=$(curl -s -H "$H" $U/agents)                                                                   # pick an agent id
curl -s -H "$H" -H 'Content-Type: application/json' \
  -d '{"agentId":"<agent-id>","workspaceId":"<workspace-id>","prompt":"Create hello.txt containing a greeting"}' $U/tasks
```

A write needs approval. List pending approvals with `GET /api/approvals?status=Pending` and decide with `POST /api/approvals/{id}/decide` and body `{"approve":true}`. Nothing is written before you approve. The dashboard does the same through its Approvals page.

## 5. First developer run (disposable repository)

`--demo` created `data/repos/calc-demo`: a tiny Python project with one failing test (`add` subtracts). Repositories can only be registered **inside** the configured `AllowedRepositoryRoots`. Before the first run, add the demo folder's parent to your configuration (see [09-CONFIGURATION.md](09-CONFIGURATION.md)):

```json
"AllowedRepositoryRoots": [ "/absolute/path/to/Autonomix/data/repos" ]
```

No root is configured by default, so registering any repository is refused until you set one. The simplest way with `run.sh` is an environment variable, which the server inherits:

```sh
scripts/stop.sh
export Autonomix__AllowedRepositoryRoots__0="$PWD/data/repos"
scripts/run.sh --demo
```

Then follow [10-DEVELOPER-WORKFLOW.md](10-DEVELOPER-WORKFLOW.md): register the project, create a work item with write root `src`, start the Developer, verify, review, and record your decision.

To make another throw-away repository:

```sh
scripts/make-disposable-repo.sh /absolute/path/to/allowed/root my-demo
```

## 6. Run the tests

```sh
dotnet test                    # needs Docker running
cd web && npm run typecheck    # UI type check
```

## Troubleshooting

| Symptom | Check |
|---|---|
| Dashboard shows Ollama unreachable | `curl http://127.0.0.1:11434/api/version`; start Ollama |
| Test runs fail immediately | Docker running? `docker image ls python:3.13-alpine` |
| `401` on every call | wrong or missing Owner token (`Authorization: Bearer <token>`) |
| `421` or `403` | the Host header must be loopback (`127.0.0.1`, `localhost`, `[::1]`); a browser Origin must be this app or the local dev server |
| Server did not start | `tail data/api.log` |
| Cannot register a repository | its path must be strictly inside an `AllowedRepositoryRoots` entry, not the root itself |
| Model asks for an unknown tool or profile | the call is denied by policy; check the agent's grants |
