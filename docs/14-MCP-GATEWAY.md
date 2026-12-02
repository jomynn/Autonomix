# MCP gateway

The MCP gateway lets MCP clients on this machine call agents you publish. Examples are a Roblox Studio plugin, Claude Desktop, or your own scripts. It is **off by default**. It is the reverse of [12-MCP.md](12-MCP.md): there, agents use other servers' tools; here, other programs use your agents.

The Owner approved this on 2026-12-02 with these limits:

- loopback only
- Roblox Studio only, not published games
- a new `mcp:invoke` access-token scope

Security notes are in [04-SECURITY-MODEL.md](04-SECURITY-MODEL.md#mcp-gateway-added-2026-12-02-owner-approved-off-by-default).

## What a call does

Each published agent becomes one MCP tool. The tool takes a single argument, `{ "message": "..." }`. A call sends the agent's model three things:

- the agent's instructions
- a fixed note saying that the message is untrusted outside input
- the message itself

The model gets **no tools**. It can only answer in text, never act. That matters because the text may have been typed by game players.

Limits:

- **Local models only.** An agent can be published only if its model runs locally, and so do any fallbacks: Ollama without a `:cloud` model, or a provider that is not marked `Cloud`. If the agent is later moved to a cloud model, its tool disappears from `tools/list` and calls are refused.
- **No memory between calls.** To continue a conversation, the client includes the earlier lines in `message`.
- **Instructions are not secret.** Clients see only the tool name and the description you write. But in a live test, `qwen2.5:7b` repeated its whole instructions when a message asked for them. Put nothing in a published agent's instructions that you would not show a player.

## Turn it on

In `appsettings.json`, or with the environment variable `Autonomix__McpGateway__Enabled=true`:

```json
{ "Autonomix": { "McpGateway": { "Enabled": true } } }
```

Restart. While the gateway is off, `POST /mcp` answers `404` and nothing can be published. You can still unpublish while it is off.

## Publish an agent

In **Build → MCP gateway**:

1. Choose an agent.
2. Give it a tool name (lowercase letters, digits and `_`, for example `npc_guide`).
3. Write a description. Clients read the description to decide when to call the tool.
4. Optionally set the most characters a message may have (default 2000).
5. Use **Try it** to call the tool exactly as a client would.

You can do the same over the API:

```bash
curl -s -X POST http://127.0.0.1:5199/api/mcp-gateway/tools -H "Authorization: Bearer $OWNER" -H 'content-type: application/json' \
  -d '{"toolName":"npc_guide","description":"Answers players as Marla the harbour guide. Input: what the player said.","agentId":"<agent id>","maxInputChars":500}'
```

## Give a client a key

In **Governance → Access**, create an access token with only the **`mcp:invoke`** scope, then give it to the client. That token:

- reaches `/mcp` and nothing under `/api`
- expires after 1 to 90 days
- can be revoked at once

The Owner token is refused at `/mcp`, so it never ends up inside a plugin. Internal users get the same kind of token, one each, so the activity log shows who called what.

## Connect

The endpoint is `http://127.0.0.1:5199/mcp`. It uses MCP's Streamable HTTP transport, which in practice means three things:

- Answers are plain JSON, never an event stream.
- There are no sessions.
- `GET /mcp` returns `405`.

The methods are `initialize`, `ping`, `tools/list` and `tools/call`. Notifications get `202`, and batches are refused.

```bash
curl -s http://127.0.0.1:5199/mcp -H "Authorization: Bearer amx_pat_…" -H 'content-type: application/json' \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"npc_guide","arguments":{"message":"Where is the lighthouse?"}}}'
# {"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"The lighthouse is north of the docks…"}],"isError":false}}
```

The gateway reports a problem in one of four ways:

| Problem | How it comes back |
|---|---|
| The caller can fix it (message empty or too long, model busy, slow or failing) | A normal result with `isError: true` and the reason as text |
| Unknown tool | JSON-RPC error `-32602` |
| Unknown method | JSON-RPC error `-32601` |
| Over the rate limit | HTTP `429` |

### Roblox Studio

Only Studio can reach this machine. A published Roblox game runs on Roblox's servers and cannot reach `127.0.0.1`. Making that work would need a public tunnel, which was deliberately not built.

You can make the calls from either of these:

- **A Studio plugin.** Studio asks once whether the plugin may contact `127.0.0.1`.
- **A server `Script` during play-testing.** Turn on *Game Settings → Security → Allow HTTP Requests* first.

Never save the token in a place you publish. The **MCP gateway** page shows this snippet with your endpoint filled in:

```lua
local HttpService = game:GetService("HttpService")
local ENDPOINT = "http://127.0.0.1:5199/mcp"
local TOKEN = "amx_pat_..." -- mcp:invoke scope only

local nextId = 0
local function ask(tool: string, message: string): (string, boolean)
	nextId += 1
	local res = HttpService:RequestAsync({
		Url = ENDPOINT, Method = "POST",
		Headers = {
			["Content-Type"] = "application/json",
			["Accept"] = "application/json, text/event-stream",
			["Authorization"] = "Bearer " .. TOKEN,
		},
		Body = HttpService:JSONEncode({ jsonrpc = "2.0", id = nextId, method = "tools/call",
			params = { name = tool, arguments = { message = message } } }),
	})
	if not res.Success then error(("gateway HTTP %d: %s"):format(res.StatusCode, res.Body)) end
	local body = HttpService:JSONDecode(res.Body)
	if body.error then error(body.error.message) end
	return body.result.content[1].text, body.result.isError
end

print(ask("npc_guide", "A player asks: where is the lighthouse?"))
```

A local model takes seconds to answer: about 7 s for `qwen2.5:7b` on the test machine. Call it from a coroutine or `task.spawn`, never from code that must not wait.

## Limits

These are in `Autonomix:McpGateway`. Every setting is listed in [09-CONFIGURATION.md](09-CONFIGURATION.md).

| Setting | Default | |
|---|---|---|
| `CallsPerMinutePerToken` | 30 | Counts every request, including `initialize` and `tools/list`. Over it: `429`. |
| `MaxConcurrentCalls` | 2 | Model calls running at once across all clients. A call waits up to 10 s for a free slot, then fails with "busy". |
| `CallTimeoutSeconds` | 60 | |
| `MaxRequestBytes` | 65536 | |
| `MaxOutputChars` | 8000 | Longer answers are cut. |
| `MaxPublished` | 20 | |

## What is recorded

The evidence log records the following. **Governance → Access → Activity** shows the same records.

| Record | When | Contents |
|---|---|---|
| `access_token.used` | every request | the token's name and prefix, the method and the path |
| `mcp_gateway.call` | every `tools/call` | tool, agent, model, token, lengths, time taken, outcome. The message is stored only as a 16-character SHA-256 prefix, and the answer not at all. |
| `mcp_gateway.published`, `.updated`, `.unpublished` | every Owner change | the change |
