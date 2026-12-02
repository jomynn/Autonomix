import { useEffect, useState } from "react";
import { href, navigate, type Route } from "../router";
import { get, post, put } from "../api";
import { Err, Modal, useAction, useLoad } from "../ui";

type Tool = { name: string; kind: string; roles: string[] };
type Drag = { type: "model" | "tool" | "profile"; value: string };

const blank = { name: "", role: "General", model: "qwen2.5:7b", instructions: "", tools: [] as string[], runProfiles: [] as string[], approvalRequired: [] as string[],
  maxIterations: 12, maxToolCalls: 40, maxDurationSeconds: 600, toolTimeoutSeconds: 60 };
type Draft = typeof blank & { id?: string };

const fromAgent = (a: any): Draft => ({ id: a.id, name: a.name, role: a.role, model: a.model, instructions: a.instructions, tools: a.grants.tools,
  runProfiles: a.grants.runProfiles, approvalRequired: a.grants.approvalRequired, maxIterations: a.maxIterations, maxToolCalls: a.maxToolCalls,
  maxDurationSeconds: a.maxDurationSeconds, toolTimeoutSeconds: a.toolTimeoutSeconds });

const body = (d: Draft) => ({ name: d.name, role: d.role, model: d.model, instructions: d.instructions,
  grants: { tools: d.tools, runProfiles: d.runProfiles, approvalRequired: d.approvalRequired.filter((t) => d.tools.includes(t)) },
  maxIterations: d.maxIterations, maxToolCalls: d.maxToolCalls, maxDurationSeconds: d.maxDurationSeconds, toolTimeoutSeconds: d.toolTimeoutSeconds });

const kindColour: Record<string, string> = { Read: "info", Write: "warn", Execute: "bad", Review: "ok", External: "model", Memory: "warn" };

export function Agents({ route }: { route: Route }) {
  const agents = useLoad(() => get("/agents"), []);
  const tools = useLoad<Tool[]>(() => get("/tools"), []);
  const status = useLoad(() => get("/status"), []);
  const [d, setD] = useState<Draft | null>(null);
  const [drag, setDrag] = useState<Drag | null>(null);
  const [over, setOver] = useState<string | null>(null);
  const [checks, setChecks] = useState<Record<string, any>>({});
  const act = useAction();

  // The address holds the editor: /agents/new or /agents/<id>. Opening, saving and cancelling change the address.
  const sub = route.sub[0] ?? null;
  useEffect(() => {
    if (!sub) { setD(null); return; }
    if (sub === "new") { setD((x) => (x && !x.id ? x : { ...blank })); return; }
    const found = (agents.data ?? []).find((x: any) => x.id === sub);
    if (found) setD((x) => (x?.id === found.id ? x : fromAgent(found)));
  }, [sub, agents.data]); // eslint-disable-line react-hooks/exhaustive-deps
  const missing = !!sub && sub !== "new" && agents.data && !agents.data.some((x: any) => x.id === sub);
  const localModels: string[] = (status.data?.ollama.models ?? []).filter((m: any) => !m.remote).map((m: any) => m.name);
  const profiles: string[] = status.data?.runProfiles ?? [];
  const toolList: Tool[] = tools.data ?? [];

  /** Why this drop would not be allowed, or null. A hint only: the server decides. */
  const refusal = (a: any, g: Drag | null): string | null => {
    if (!g) return null;
    if (g.type === "model") return a.model === g.value ? "already uses this model" : null;
    const needed = g.type === "profile" ? "run_profile" : g.value;
    const t = toolList.find((x) => x.name === needed);
    if (t && t.roles && !t.roles.includes(a.role)) return `${a.role} agents may not hold ${t.kind.toLowerCase()} tools`;
    if (g.type === "tool" && a.grants.tools.includes(g.value)) return "already granted";
    if (g.type === "profile" && a.grants.runProfiles.includes(g.value)) return "already granted";
    return null;
  };

  const apply = (a: any, g: Drag) => act.run(async () => {
    const x = fromAgent(a);
    if (g.type === "model") x.model = g.value;
    if (g.type === "tool") x.tools = [...new Set([...x.tools, g.value])];
    if (g.type === "profile") { x.runProfiles = [...new Set([...x.runProfiles, g.value])]; x.tools = [...new Set([...x.tools, "run_profile"])]; }
    await put("/agents/" + a.id, body(x)); await agents.reload();
  });

  const remove = (a: any, kind: "tool" | "profile", v: string) => act.run(async () => {
    const x = fromAgent(a);
    if (kind === "tool") { x.tools = x.tools.filter((t) => t !== v); x.approvalRequired = x.approvalRequired.filter((t) => t !== v); if (v === "run_profile") x.runProfiles = []; }
    else x.runProfiles = x.runProfiles.filter((p) => p !== v);
    await put("/agents/" + a.id, body(x)); await agents.reload();
  });

  const toggleApproval = (a: any, t: string) => act.run(async () => {
    const x = fromAgent(a);
    x.approvalRequired = x.approvalRequired.includes(t) ? x.approvalRequired.filter((y) => y !== t) : [...x.approvalRequired, t];
    await put("/agents/" + a.id, body(x)); await agents.reload();
  });

  const checkModel = (model: string) => {
    setChecks((c) => ({ ...c, [model]: { running: true } }));
    return post("/models/check", { model }).then((r) => setChecks((c) => ({ ...c, [model]: r })), (e) => setChecks((c) => ({ ...c, [model]: { ok: false, note: String(e.message ?? e) } })));
  };

  const save = () => act.run(async () => {
    if (!d) return;
    if (d.id) await put("/agents/" + d.id, body(d)); else await post("/agents", body(d));
    await agents.reload(); navigate(href("Agents"));
  });
  const toggle = (k: "tools" | "runProfiles" | "approvalRequired", v: string) =>
    setD((x) => x && ({ ...x, [k]: x[k].includes(v) ? x[k].filter((y) => y !== v) : [...x[k], v] }));

  const chip = (g: Drag, label: string, cls: string, title?: string) => (
    <span key={g.type + g.value} className={"chip " + cls} draggable title={title}
      onDragStart={(e) => { e.dataTransfer.setData("text/plain", JSON.stringify(g)); e.dataTransfer.effectAllowed = "copy"; setDrag(g); }}
      onDragEnd={() => { setDrag(null); setOver(null); }}>{label}</span>
  );

  return (
    <>
      <h2>Agents</h2>
      <Err e={agents.error ?? act.error} />
      <div className="banner">Drag a model, tool or run profile from the palette onto an agent. The server checks every change: a Reviewer can never hold a write or run tool, however it gets there.</div>

      <div className="card palette">
        <div className="pal-row"><b>Models</b> <span className="dim">local only</span>
          {localModels.map((m) => chip({ type: "model", value: m }, m, "model"))}
          {localModels.length === 0 && <span className="dim">none found (is Ollama running?)</span>}</div>
        <div className="pal-row"><b>Tools</b>
          {toolList.map((t) => chip({ type: "tool", value: t.name }, t.name, kindColour[t.kind], `${t.kind}${t.roles ? " · for: " + t.roles.join(", ") : ""}`))}</div>
        <div className="pal-row"><b>Run profiles</b>
          {profiles.map((p) => chip({ type: "profile", value: p }, p, "bad", "runs a fixed command in a container"))}
          {profiles.length === 0 && <span className="dim">none configured</span>}</div>
      </div>

      {missing && <div className="card dim">There is no agent with id <code>{sub}</code>.</div>}
      <div className="gap" style={{ marginBottom: 10 }}><button className="btn" onClick={() => navigate(href("Agents", ["new"]))}>New agent</button></div>
      {d && (
        <Modal wide closeOnBackdrop={false} title={d.id ? `Edit agent: ${d.name || "…"}` : "New agent"} onClose={() => { act.clear(); navigate(href("Agents")); }}
          footer={<><span className="grow" /><button className="btn ghost" onClick={() => { act.clear(); navigate(href("Agents")); }}>Cancel</button><button className="btn" disabled={act.busy} onClick={save}>Save</button></>}>
          <Err e={act.error} />
          <div className="row">
            <input placeholder="name" value={d.name} onChange={(e) => setD({ ...d, name: e.target.value })} />
            <select value={d.role} disabled={!!d.id} onChange={(e) => setD({ ...d, role: e.target.value })}><option>General</option><option>Developer</option><option>Reviewer</option></select>
            <select value={d.model} onChange={(e) => setD({ ...d, model: e.target.value })}>
              {[...new Set([d.model, ...localModels])].map((m) => <option key={m}>{m}</option>)}</select>
          </div>
          <textarea className="gap" placeholder="instructions" value={d.instructions} onChange={(e) => setD({ ...d, instructions: e.target.value })} />
          <h3>Tools</h3>
          <div className="row" style={{ alignItems: "flex-start" }}>{toolList.map((t) => (
            <label key={t.name}><input type="checkbox" checked={d.tools.includes(t.name)} onChange={() => toggle("tools", t.name)} /> {t.name} <span className="dim">({t.kind})</span>
              {d.tools.includes(t.name) && <label className="dim"> · <input type="checkbox" checked={d.approvalRequired.includes(t.name)} onChange={() => toggle("approvalRequired", t.name)} /> needs approval</label>}</label>
          ))}</div>
          <h3>Run profiles</h3>
          <div className="row">{profiles.map((p) => <label key={p}><input type="checkbox" checked={d.runProfiles.includes(p)} onChange={() => toggle("runProfiles", p)} /> {p}</label>)}{profiles.length === 0 && <span className="dim">none configured</span>}</div>
          <h3>Limits</h3>
          <div className="row">
            {(["maxIterations", "maxToolCalls", "maxDurationSeconds", "toolTimeoutSeconds"] as const).map((k) => (
              <label key={k} className="dim">{k} <input type="number" style={{ width: 80 }} value={d[k]} onChange={(e) => setD({ ...d, [k]: Number(e.target.value) })} /></label>))}
          </div>
        </Modal>
      )}

      {(agents.data ?? []).map((a: any) => {
        const why = refusal(a, drag);
        const state = !drag ? "" : why ? "no" : over === a.id ? "yes hot" : "yes";
        return (
          <div className={"card agent " + state} key={a.id}
            onDragOver={(e) => { if (drag && !why) { e.preventDefault(); setOver(a.id); } }}
            onDragLeave={() => setOver((o) => (o === a.id ? null : o))}
            onDrop={(e) => { e.preventDefault(); const g = drag; setDrag(null); setOver(null); if (g && !refusal(a, g)) void apply(a, g); }}>
            <div className="row"><b>{a.name}</b><span className="pill info">{a.role}</span><span className="pill">{a.model}</span>
              <button className="btn ghost" style={{ padding: "2px 10px" }} disabled={checks[a.model]?.running} onClick={() => checkModel(a.model)} title="Sends one probe to the model and checks that it makes a real tool call">Test tool calls</button>
              {checks[a.model] && !checks[a.model].running && <span className={"pill " + (checks[a.model].ok ? "ok" : "bad")} title={checks[a.model].note}>{checks[a.model].ok ? `tool calls work · ${(checks[a.model].ms / 1000).toFixed(1)}s` : "cannot call tools"}</span>}
              {checks[a.model]?.running && <span className="pill warn">testing…</span>}
              <span className="grow" />
              <button className="btn ghost" onClick={() => navigate(href("Agents", [a.id]))}>Edit</button></div>
            <div className="dim gap">{a.instructions.slice(0, 160)}{a.instructions.length > 160 ? "…" : ""}</div>
            <div className="gap chips">
              {a.grants.tools.map((t: string) => {
                const k = toolList.find((x) => x.name === t)?.kind ?? "Read"; const ap = a.grants.approvalRequired.includes(t);
                return <span key={t} className={"chip static " + kindColour[k]}>
                  <span title="click to require / stop requiring your approval" style={{ cursor: "pointer" }} onClick={() => toggleApproval(a, t)}>{t}{ap ? " ✋" : ""}</span>
                  <button className="x" title="remove" onClick={() => remove(a, "tool", t)}>×</button></span>;
              })}
              {a.grants.runProfiles.map((p: string) => <span key={p} className="chip static bad">▶ {p}<button className="x" title="remove" onClick={() => remove(a, "profile", p)}>×</button></span>)}
              {a.grants.tools.length === 0 && <span className="dim">no tools</span>}
            </div>
            {checks[a.model] && !checks[a.model].running && !checks[a.model].ok && <div className="hint bad">✖ {checks[a.model].note}{checks[a.model].preview ? ` · it said: "${checks[a.model].preview}"` : ""}</div>}
            {drag && <div className={"hint " + (why ? "bad" : "ok")}>{why ? "✖ " + why : "drop to add"}</div>}
          </div>
        );
      })}
    </>
  );
}
