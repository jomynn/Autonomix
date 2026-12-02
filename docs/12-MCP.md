# MCP servers

Agents can use tools from [MCP](https://modelcontextprotocol.io) servers. This is **off by default** and every step that widens what agents can reach is the Owner's. Security notes: [04-SECURITY-MODEL.md](04-SECURITY-MODEL.md#mcp-servers-added-2026-12-02-off-by-default).

What is supported: stdio servers in a local Docker image, text results. Not supported: remote (HTTP) servers, servers that need credentials, images and other binary results.

## Turn it on

In `appsettings.json` (or the environment variable `Autonomix__Mcp__Enabled=true`):

```json
{ "Autonomix": { "Mcp": { "Enabled": true } } }
```

## In the web UI

**Build → MCP servers** does everything below without curl: add a server (it stays off), **Review tool list** to see exactly what agents would be told, **Approve this exact list**, then set each tool's risk and whether it runs without approval. When you review a server again, tools whose description changed since your last approval are marked **description changed**, new ones **new**, and dropped ones are listed. A drifted server shows the reason in red and stays off until you review and approve again. While MCP is turned off, the page says so and shows how to turn it on. Approved MCP tools then appear in the Agents page's tool palette, and calls that need approval show up in Approvals like any other.

## Add a server

The server must already exist as a local image; it is never pulled. It runs with **no network** and nothing of the host mounted, so it suits servers that work from their own image (documentation search, calculators, format converters), not ones that call web services.

1. **Register it.** It starts Pending, and none of its tools is visible.

   ```bash
   curl -s -X POST http://127.0.0.1:5199/api/mcp/servers -H "Authorization: Bearer $TOKEN" -H 'content-type: application/json' \
     -d '{"name":"docs","image":"local/docs-mcp:1","command":["node","server.js"],"env":{"LOG_LEVEL":"warn"}}'
   ```

   `name` is 1-24 lowercase letters, digits or dashes. Limits you can set: `memoryMb` (64-2048, default 256), `cpus` (0.1-2, default 0.5), `callTimeoutSeconds` (1-300, default 30), `maxResultChars` (500-100000, default 12000).

2. **Probe it.** This starts the container once and lists its tools, with the names agents will see and a `manifestSha`. Nothing is pinned.

   ```bash
   curl -s -X POST http://127.0.0.1:5199/api/mcp/servers/<id>/probe -H "Authorization: Bearer $TOKEN"
   ```

   Read each tool's description: it is text the model will read as an instruction.

3. **Approve it** with the `manifestSha` and `imageId` you reviewed. The server is probed again; if its tool list or its image changed since your look, approval is refused.

   ```bash
   curl -s -X POST http://127.0.0.1:5199/api/mcp/servers/<id>/approve -H "Authorization: Bearer $TOKEN" \
     -H 'content-type: application/json' -d '{"manifestSha":"<sha from the probe>","imageId":"<imageId from the probe>"}'
   ```

4. **Grant tools to an agent** like any other tool, by name: `mcp__<server>__<tool>`, for example `mcp__docs__search`. General and Developer agents can hold them; Reviewers cannot.

## Per-tool settings

Each tool starts as risk `External`, and **every call waits for your approval** in the Approvals page. For a tool that only reads, you can mark it `Read` and let it run without approval:

```bash
curl -s -X PUT http://127.0.0.1:5199/api/mcp/tools/<tool id> -H "Authorization: Bearer $TOKEN" \
  -H 'content-type: application/json' -d '{"risk":"Read","autoAllow":true}'
```

`autoAllow` is refused for any risk other than `Read`. Approving a server again (after drift) turns `autoAllow` off for all its tools.

## Status and drift

| Status | Meaning |
|---|---|
| Pending | Registered, not approved. No tool visible. |
| Approved | Its pinned tools can be granted and called. |
| Drifted | When it last started, its tool list or image differed from what you approved. Its tools are off until you probe and approve again. |
| Disabled | You turned it off (`POST /api/mcp/servers/<id>/disable`). |

The container starts on the first call (it gets `Mcp.StartTimeoutSeconds`, default 30, to start and list its tools, separate from each call's own limit) and stops after `Mcp.IdleStopSeconds` without calls, after a call times out, or when the server is disabled, approved again or deleted.

## API

| Route | Does |
|---|---|
| `GET /api/mcp/servers` | Servers with their pinned tools. Environment values are not returned, only names. |
| `POST /api/mcp/servers` | Register. |
| `POST /api/mcp/servers/{id}/probe` | Start once, list tools, return the proposed manifest. |
| `POST /api/mcp/servers/{id}/approve` | Pin the manifest and image; body `{"manifestSha": "…", "imageId": "…"}` from the probe you reviewed. |
| `POST /api/mcp/servers/{id}/disable` | Turn off. |
| `DELETE /api/mcp/servers/{id}` | Remove the server and its pins. Agents that hold its tools keep the grant, but the tool no longer exists. |
| `PUT /api/mcp/tools/{id}` | Set `risk` and `autoAllow`. |

Evidence records: `mcp_server_registered`, `mcp_probe`, `mcp_server_approved`, `mcp_server_disabled`, `mcp_server_deleted`, `mcp_tool_updated`, `mcp_drift`, plus the usual `policy_decision` and `tool_executed` for each call.
