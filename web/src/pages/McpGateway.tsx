import { useState } from "react";
import { del, get, post, put } from "../api";
import { Err, useAction, useLoad, when } from "../ui";

type Published = { id: string; toolName: string; description: string; agentId: string; enabled: boolean; maxInputChars: number; createdAt: string; updatedAt: string };
type Gateway = {
  enabled: boolean; endpoint: string; tools: Published[];
  limits: { maxPublished: number; callsPerMinutePerToken: number; maxConcurrentCalls: number; callTimeoutSeconds: number; maxOutputChars: number };
};
type Agent = { id: string; name: string; model: string; role: string };

const blank = { toolName: "", description: "", agentId: "", maxInputChars: 2000 };

const luau = (endpoint: string, tool: string) => `-- Roblox Studio only: a published game runs on Roblox's servers and cannot reach this machine.
-- Put this in a plugin (Studio asks once to allow 127.0.0.1) or, for play-testing, in a server Script
-- with Game Settings > Security > Allow HTTP Requests on. Never ship the token in a published place.
local HttpService = game:GetService("HttpService")
local ENDPOINT = "${endpoint}"
local TOKEN = "amx_pat_..." -- an access token with the mcp:invoke scope (Governance > Access)

local nextId = 0
local function ask(tool: string, message: string): (string, boolean)
	nextId += 1
	local res = HttpService:RequestAsync({
		Url = ENDPOINT,
		Method = "POST",
		Headers = {
			["Content-Type"] = "application/json",
			["Accept"] = "application/json, text/event-stream",
			["Authorization"] = "Bearer " .. TOKEN,
		},
		Body = HttpService:JSONEncode({
			jsonrpc = "2.0", id = nextId, method = "tools/call",
			params = { name = tool, arguments = { message = message } },
		}),
	})
	if not res.Success then
		error(("gateway HTTP %d: %s"):format(res.StatusCode, res.Body))
	end
	local body = HttpService:JSONDecode(res.Body)
	if body.error then error(body.error.message) end
	return body.result.content[1].text, body.result.isError
end

local answer, failed = ask("${tool}", "A player asks: where is the lighthouse?")
print(failed and "tool error: " .. answer or answer)`;

/** Owner page: publish agents as tools that local MCP clients (a Roblox Studio plugin, Claude Desktop, scripts) can call at /mcp. */
export function McpGateway() {
  const gw = useLoad<Gateway>(() => get("/mcp-gateway"), []);
  const agents = useLoad<Agent[]>(() => get("/agents"), []);
  const act = useAction();
  const [d, setD] = useState(blank);
  const [tryText, setTryText] = useState<Record<string, string>>({});
  const [tryOut, setTryOut] = useState<Record<string, { ok: boolean; text: string }>>({});
  const g = gw.data;
  const byId = Object.fromEntries((agents.data ?? []).map((a) => [a.id, a]));
  const looksCloud = (m: string) => /(:|-)cloud($|-)/i.test(m);

  const publish = () => act.run(async () => {
    await post("/mcp-gateway/tools", { ...d, toolName: d.toolName.trim(), description: d.description.trim(), enabled: true });
    setD(blank); gw.reload();
  });
  const toggle = (t: Published) => act.run(async () => { await put(`/mcp-gateway/tools/${t.id}`, { ...t, enabled: !t.enabled }); gw.reload(); });
  const remove = (t: Published) => {
    if (!confirm(`Unpublish "${t.toolName}"? Clients calling it get "no published tool" at once.`)) return;
    void act.run(async () => { await del(`/mcp-gateway/tools/${t.id}`); gw.reload(); });
  };
  const test = (t: Published) => act.run(async () => {
    setTryOut((x) => ({ ...x, [t.id]: { ok: true, text: "…" } }));
    const r = await post<{ ok: boolean; text: string }>(`/mcp-gateway/tools/${t.toolName}/test`, { message: tryText[t.id] ?? "" });
    setTryOut((x) => ({ ...x, [t.id]: r }));
  });

  return (
    <>
      <h2>MCP gateway</h2>
      <div className="banner">
        Local MCP clients (a Roblox Studio plugin, Claude Desktop, your scripts) can call the agents you publish here. A call sends the
        client's message to the agent's model with the agent's instructions and <b>no tools</b>: it can answer, never act. Only agents on
        local models can be published. Clients need an access token with the <b className="mono">mcp:invoke</b> scope (Governance → Access);
        the Owner token is refused. Every call is in the evidence log (Access → Activity).
      </div>
      <Err e={act.error ?? gw.error ?? agents.error} />
      {g && !g.enabled && (
        <div className="card">
          <b>The gateway is turned off.</b> Turn it on in <code>appsettings.json</code> with{" "}
          <code>{`{ "Autonomix": { "McpGateway": { "Enabled": true } } }`}</code> or the environment variable{" "}
          <code>Autonomix__McpGateway__Enabled=true</code>, then restart. Until then <code>/mcp</code> answers 404.
        </div>
      )}
      {g && (
        <div className="card">
          <div className="row"><span className="dim">Endpoint</span> <code className="grow">{g.endpoint}</code>
            <span className={"pill " + (g.enabled ? "ok" : "bad")}>{g.enabled ? "on" : "off"}</span></div>
          <div className="dim gap">
            Limits: {g.limits.callsPerMinutePerToken} requests per minute per token · {g.limits.maxConcurrentCalls} model calls at once ·{" "}
            {g.limits.callTimeoutSeconds}s per call · answers cut at {g.limits.maxOutputChars} characters · {g.tools.length} of {g.limits.maxPublished} published
          </div>
        </div>
      )}

      <h3>Publish an agent</h3>
      <div className="card">
        <div className="row">
          <select value={d.agentId} onChange={(e) => setD({ ...d, agentId: e.target.value })}>
            <option value="">Choose an agent…</option>
            {(agents.data ?? []).map((a) => (
              <option key={a.id} value={a.id} disabled={looksCloud(a.model)}>{a.name} — {a.model}</option>
            ))}
          </select>
          <input className="mono" placeholder="tool_name (e.g. npc_guide)" value={d.toolName} maxLength={40}
            onChange={(e) => setD({ ...d, toolName: e.target.value.toLowerCase().replace(/[^a-z0-9_]/g, "_") })} />
          <label className="dim">Max message <input type="number" min={1} max={20000} value={d.maxInputChars} style={{ width: 90 }}
            onChange={(e) => setD({ ...d, maxInputChars: Number(e.target.value) })} /> chars</label>
        </div>
        <textarea className="gap" rows={2} style={{ width: "100%" }} maxLength={500} placeholder="Description clients see, e.g. 'Answers players as the harbour guide NPC. Input: what the player said.'"
          value={d.description} onChange={(e) => setD({ ...d, description: e.target.value })} />
        <div className="row gap"><span className="dim grow">Clients see only the tool name and this description, but a player can often talk a model into repeating its instructions: put nothing secret in them.</span>
          <button className="btn" disabled={act.busy || !g?.enabled || !d.agentId || !d.toolName || !d.description.trim()} onClick={publish}>Publish</button></div>
      </div>

      <h3>Published</h3>
      {(g?.tools ?? []).length === 0 ? <div className="card dim">Nothing published yet.</div> : (g!.tools.map((t) => {
        const a = byId[t.agentId];
        return (
          <div key={t.id} className={"card" + (t.enabled ? "" : " faded")}>
            <div className="row">
              <b className="mono grow">{t.toolName}</b>
              <span className="dim">{a ? `${a.name} · ${a.model}` : "agent deleted"}</span>
              <span className={"pill " + (t.enabled ? "ok" : "")}>{t.enabled ? "enabled" : "disabled"}</span>
              <button className="btn ghost" disabled={act.busy || !g!.enabled} onClick={() => toggle(t)}>{t.enabled ? "Disable" : "Enable"}</button>
              <button className="btn ghost" disabled={act.busy} onClick={() => remove(t)}>Unpublish</button>
            </div>
            <div className="dim gap">{t.description} · max {t.maxInputChars} chars · published {when(t.createdAt)}</div>
            {g!.enabled && t.enabled && (
              <div className="row gap">
                <input className="grow" placeholder="Try it: what a player would say" value={tryText[t.id] ?? ""} maxLength={t.maxInputChars}
                  onChange={(e) => setTryText((x) => ({ ...x, [t.id]: e.target.value }))} />
                <button className="btn" disabled={act.busy || !(tryText[t.id] ?? "").trim()} onClick={() => test(t)}>Send</button>
              </div>
            )}
            {tryOut[t.id] && <pre className={"gap" + (tryOut[t.id].ok ? "" : " bad")} style={{ whiteSpace: "pre-wrap" }}>{tryOut[t.id].text}</pre>}
          </div>
        );
      }))}

      <h3>Connect from Roblox Studio</h3>
      <div className="dim" style={{ marginBottom: 8 }}>Luau for a Studio plugin. Other MCP clients use the same endpoint with the header <code>Authorization: Bearer amx_pat_…</code>.</div>
      <pre className="card mono" style={{ whiteSpace: "pre", overflowX: "auto" }}>{luau(g?.endpoint ?? "http://127.0.0.1:5199/mcp", g?.tools[0]?.toolName ?? "npc_guide")}</pre>
    </>
  );
}
