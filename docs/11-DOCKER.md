# Running Autonomix in Docker

`compose.yaml` starts two services: **autonomix** (UI + API) and **ollama** (the model server). Everything stays on your machine.

```sh
docker compose up -d --build
docker compose exec ollama ollama pull qwen2.5:7b
docker compose exec autonomix cat /data/owner-token     # paste this into the sign-in box
open http://127.0.0.1:5199
```

Stop with `docker compose down`. Your data lives in the `autonomix-data` volume and models in `ollama-models`; `down` keeps both, `down -v` deletes them.

## What is different from running natively

| | Native (`scripts/run.sh`) | Docker |
|---|---|---|
| Agent test runs (run profiles) | work, in locked-down containers | **not available**: the image has no Docker CLI and is never given the Docker socket |
| Developer workflow (verify step) | works | creating work items works, but the platform's verification step cannot run tests, so work items will not pass verification |
| Chat, General agents, teams, hand-off, schedules, monitor | work | work |
| Models | Ollama on the host | Ollama in the compose network, addressed as `@ollama/<model>` |

Why no Docker socket: access to the socket is root on the host. Giving it to a service that runs model-directed code would defeat the sandboxing this project exists to provide. If you need verified developer runs, run Autonomix natively.

## How the security rules still hold

- **Host side is loopback only.** The compose file publishes `127.0.0.1:5199:5199`. Do not change it to `5199:5199`. The API itself still rejects requests whose Host header is not loopback (HTTP 421) and needs the Owner token.
- **Listening on all interfaces inside the container** is allowed only when both `Autonomix__ContainerListen=true` and the .NET runtime reports it is in a container. On a normal machine that setting does nothing and startup still refuses non-loopback addresses.
- **Ollama has no published port.** Only the autonomix service can reach it.
- **The provider check resolves host names.** `ollama` counts as local only if every address it resolves to is loopback or private. It is re-checked on every model call, not only at startup. Names that do not resolve are refused.
- **Hardening of the autonomix service:** non-root user (uid 10001), read-only root filesystem (writable `/data`, `/tmp` and the home folder as tmpfs), all capabilities dropped, `no-new-privileges`.
- **Cloud providers stay off** (`Autonomix__AllowCloud=false`).

## Using a GPU, another model, or an existing Ollama

- NVIDIA GPU: uncomment the `deploy` block in `compose.yaml`.
- Another model: pull it, then create an agent whose model is `@ollama/<name>`.
- Ollama already running elsewhere: remove the `ollama` service and point `Autonomix__Providers__0__BaseUrl` at its private-network address (for example `http://192.168.1.20:11434/v1`). A public address is refused unless you mark the provider as cloud and turn cloud on.
- Context size: the OpenAI-compatible API ignores the per-request context setting, so the compose file sets `OLLAMA_CONTEXT_LENGTH=8192` on the ollama service.

## Status

The image was built and smoke-tested on one machine: starts healthy, seeds the three default agents, serves the UI, rejects missing tokens and wrong Host headers, token file mode 600, read-only root filesystem. It has **not** been run through the full `compose.yaml` with a real Ollama and a model, and it has had no independent security review.
