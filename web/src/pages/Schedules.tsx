import { useState } from "react";
import { del, get, post, put } from "../api";
import { Err, Pill, useAction, useLoad, when } from "../ui";

const blank = { name: "", agentId: "", prompt: "", intervalMinutes: 60, enabled: true };

export function Schedules() {
  const list = useLoad(() => get("/schedules"), []);
  const agents = useLoad(() => get("/agents"), []);
  const [d, setD] = useState<typeof blank & { id?: string }>(blank);
  const act = useAction();
  const general: any[] = (agents.data ?? []).filter((a: any) => a.role === "General");
  const name = (id: string) => (agents.data ?? []).find((a: any) => a.id === id)?.name ?? "(deleted)";
  const save = () => act.run(async () => {
    const body = { name: d.name, agentId: d.agentId, prompt: d.prompt, intervalMinutes: Number(d.intervalMinutes), enabled: d.enabled };
    if (d.id) await put(`/schedules/${d.id}`, body); else await post("/schedules", body);
    setD(blank); list.reload();
  });

  return (
    <>
      <h2>Schedules</h2>
      <div className="banner">A schedule sends a prompt to a General agent every N minutes (minimum 5). It runs in its own empty sandbox with no write access, under that agent's grants, and is skipped if the previous run is still going. Calls that need approval wait for you in Approvals. Only you can create or change schedules.</div>
      <Err e={list.error ?? agents.error ?? act.error} />
      {(list.data ?? []).map((s: any) => (
        <div className="card" key={s.id}>
          <b>{s.name}</b> <span className="dim">→ {name(s.agentId)} · every {s.intervalMinutes} min</span> <Pill v={s.enabled ? "Running" : "Cancelled"} />
          <div className="mono">{s.prompt}</div>
          <div className="dim">next {s.enabled ? when(s.nextRunAt) : "paused"} · last {when(s.lastRunAt)}</div>
          <div className="gap">
            <button className="btn" onClick={() => act.run(async () => { await post(`/schedules/${s.id}/run`); list.reload(); })}>Run now</button>{" "}
            <button className="btn" onClick={() => setD({ id: s.id, name: s.name, agentId: s.agentId, prompt: s.prompt, intervalMinutes: s.intervalMinutes, enabled: s.enabled })}>Edit</button>{" "}
            <button className="btn" onClick={() => act.run(async () => { await put(`/schedules/${s.id}`, { name: s.name, agentId: s.agentId, prompt: s.prompt, intervalMinutes: s.intervalMinutes, enabled: !s.enabled }); list.reload(); })}>{s.enabled ? "Pause" : "Resume"}</button>{" "}
            <button className="btn" onClick={() => { if (confirm(`Delete schedule "${s.name}"?`)) void act.run(async () => { await del(`/schedules/${s.id}`); list.reload(); }); }}>Delete</button>
          </div>
        </div>
      ))}
      {list.data?.length === 0 && <div className="dim">No schedules yet.</div>}
      <h3>{d.id ? "Edit schedule" : "New schedule"}</h3>
      <div className="card">
        <input className="wide" placeholder="Name" value={d.name} onChange={(e) => setD({ ...d, name: e.target.value })} />
        <div className="gap"><select value={d.agentId} onChange={(e) => setD({ ...d, agentId: e.target.value })}>
          <option value="">Choose a General agent…</option>
          {general.map((a) => <option key={a.id} value={a.id}>{a.name} ({a.model})</option>)}
        </select> every <input type="number" min={5} value={d.intervalMinutes} onChange={(e) => setD({ ...d, intervalMinutes: Number(e.target.value) })} style={{ width: 80 }} /> minutes</div>
        <textarea className="wide" rows={4} placeholder="Prompt" value={d.prompt} onChange={(e) => setD({ ...d, prompt: e.target.value })} />
        <div className="gap">
          <button className="btn" disabled={!d.name || !d.agentId || !d.prompt} onClick={save}>{d.id ? "Save" : "Create"}</button>{" "}
          {d.id && <button className="btn" onClick={() => setD(blank)}>Cancel</button>}
        </div>
      </div>
    </>
  );
}
