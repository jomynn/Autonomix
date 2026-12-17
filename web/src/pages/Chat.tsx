import { useEffect, useState } from "react";
import { get, post } from "../api";
import { Err, Pill, useAction, useLoad } from "../ui";
import { Typing } from "../motion";
import type { Live } from "../App";
import { href, navigate, type Route } from "../router";

export function Chat({ live, route }: { live: Live; route: Route }) {
  const agents = useLoad(() => get("/agents"), []);
  const spaces = useLoad(() => get("/workspaces"), []);
  const [agentId, setAgentId] = useState("");
  const [wsId, setWsId] = useState("");
  // The address holds the conversation: /chat/<sessionId>.
  const sessionId = route.sub[0] ?? null;
  const setSessionId = (id: string | null, replace = false) => navigate(href("Chat", [id]), { replace });
  const sessions = useLoad(() => get("/sessions"), [sessionId]);
  const [prompt, setPrompt] = useState("");
  const [taskId, setTaskId] = useState<string | null>(null);
  const [file, setFile] = useState<{ path: string; content: string } | null>(null);
  const act = useAction();

  const sandboxes = (spaces.data ?? []).filter((w: any) => w.kind === "Sandbox");
  const chatAgents = (agents.data ?? []).filter((a: any) => a.role === "General");
  useEffect(() => { if (!agentId && chatAgents[0]) setAgentId(chatAgents[0].id); }, [agents.data]); // eslint-disable-line
  useEffect(() => {      // opening /chat/<id> selects that conversation's agent
    const s = (sessions.data ?? []).find((x: any) => x.id === sessionId);
    if (s && s.agentId !== agentId) setAgentId(s.agentId);
  }, [sessionId, sessions.data]); // eslint-disable-line
  useEffect(() => { if (!wsId && sandboxes[0]) setWsId(sandboxes[0].id); }, [spaces.data]); // eslint-disable-line

  const msgs = useLoad(() => (sessionId ? get(`/sessions/${sessionId}/messages`) : Promise.resolve([])), [sessionId, live.tick]);
  const task = useLoad(() => (taskId ? get("/tasks/" + taskId) : Promise.resolve(null)), [taskId, live.tick]);
  const files = useLoad(() => (wsId ? get(`/workspaces/${wsId}/files`) : Promise.resolve([])), [wsId, live.tick]);
  const running = task.data && ["Queued", "Running", "WaitingApproval"].includes(task.data.status);

  const send = () => act.run(async () => {
    const t = await post("/tasks", { agentId, workspaceId: wsId, prompt, sessionId, writeRoots: [] });
    setTaskId(t.id); setPrompt(""); if (t.sessionId !== sessionId) setSessionId(t.sessionId, !!sessionId);
  });
  const newSandbox = () => act.run(async () => {
    const w = await post("/workspaces", { name: "sandbox-" + new Date().toISOString().slice(0, 16).replace(/[:T]/g, "-") });
    await spaces.reload(); setWsId(w.id);
  });
  const open = (name: string) => act.run(async () => { const f = await get(`/workspaces/${wsId}/file?path=${encodeURIComponent(name)}`); setFile({ path: f.path, content: f.binary ? "(binary file)" : f.content }); });

  return (
    <>
      <h2>Agent workspace</h2>
      <Err e={act.error ?? agents.error ?? spaces.error} />
      <div className="card row">
        <select value={agentId} onChange={(e) => { setAgentId(e.target.value); setSessionId(null); }}>{chatAgents.map((a: any) => <option key={a.id} value={a.id}>{a.name}</option>)}</select>
        <select value={wsId} onChange={(e) => setWsId(e.target.value)}>{sandboxes.map((w: any) => <option key={w.id} value={w.id}>{w.name}</option>)}</select>
        <button className="btn ghost" onClick={newSandbox}>New sandbox</button>
        <button className="btn ghost" onClick={() => { setSessionId(null); setTaskId(null); }}>New conversation</button>
        <span className="dim">Repository work lives in Developer.</span>
      </div>
      <div className="row" style={{ alignItems: "flex-start" }}>
        <div className="grow" style={{ minWidth: 380 }}>
          {(msgs.data ?? []).map((m: any) => (
            <div key={m.id} className={"msg " + m.role}>
              {m.role === "tool" ? <><b>{m.toolName}</b> → {m.content.slice(0, 600)}</> : m.content || (m.toolCallsJson ? <span className="dim mono">{summariseCalls(m.toolCallsJson)}</span> : "")}
              {m.role === "assistant" && m.content && m.toolCallsJson ? <div className="dim mono">{summariseCalls(m.toolCallsJson)}</div> : null}
            </div>
          ))}
          {running && taskId && live.deltas[taskId] && <div className="msg assistant">{live.deltas[taskId]}<span className="caret" aria-hidden /></div>}
          {running && taskId && !live.deltas[taskId] && <div className="msg assistant"><Typing /></div>}
          {task.data && <div className="row dim"><Pill v={task.data.status} /> {task.data.iterations} turns · {task.data.toolCalls} tool calls{task.data.error && <span className="pill bad">{task.data.error}</span>}
            {running && <button className="btn bad" onClick={() => act.run(() => post(`/tasks/${taskId}/cancel`))}>Cancel</button>}</div>}
          {task.data?.status === "WaitingApproval" && <div className="banner">Waiting for your approval. See the Approvals page.</div>}
          <textarea className="gap" placeholder="Ask the agent…" value={prompt} onChange={(e) => setPrompt(e.target.value)} />
          <button className="btn" disabled={act.busy || running || !prompt.trim() || !agentId || !wsId} onClick={send}>Send</button>
        </div>
        <div style={{ width: 280 }}>
          <h3>Artifacts</h3>
          <div className="card">{(files.data ?? []).map((f: any) => (
            <div key={f.name}>{f.isDirectory ? "📁 " + f.name : <a href="#" onClick={(e) => { e.preventDefault(); open(f.name); }}>{f.name}</a>} <span className="dim">{f.isDirectory ? "" : f.size + " B"}</span></div>
          ))}{(files.data ?? []).length === 0 && <span className="dim">empty</span>}</div>
          {file && <><b className="mono">{file.path}</b><pre>{file.content}</pre></>}
        </div>
      </div>
    </>
  );
}

function summariseCalls(json: string) {
  try { return JSON.parse(json).map((c: any) => `${c.name}(${JSON.stringify(c.arguments).slice(0, 120)})`).join("  "); } catch { return ""; }
}
