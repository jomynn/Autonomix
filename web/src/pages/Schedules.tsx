import { useState } from "react";
import { Countdown } from "../motion";
import { del, get, post, put } from "../api";
import { Err, Modal, Pill, useAction, useLoad, when } from "../ui";

const blank = { name: "", agentId: "", prompt: "", intervalMinutes: 60, enabled: true };

export function Schedules() {
  const list = useLoad(() => get("/schedules"), []);
  const agents = useLoad(() => get("/agents"), []);
  const [d, setD] = useState<(typeof blank & { id?: string }) | null>(null);   // null: no dialog open
  const act = useAction();
  const general: any[] = (agents.data ?? []).filter((a: any) => a.role === "General");
  const name = (id: string) => (agents.data ?? []).find((a: any) => a.id === id)?.name ?? "(deleted)";
  const save = () => act.run(async () => {
    if (!d) return;
    const body = { name: d.name, agentId: d.agentId, prompt: d.prompt, intervalMinutes: Number(d.intervalMinutes), enabled: d.enabled };
    if (d.id) await put(`/schedules/${d.id}`, body); else await post("/schedules", body);
    setD(null); list.reload();
  });

  return (
    <>
      <h2>Schedules</h2>
      <div className="banner">A schedule sends a prompt to a General agent every N minutes (minimum 5). It runs in its own empty sandbox with no write access, under that agent's grants, and is skipped if the previous run is still going. Calls that need approval wait for you in Approvals. Only you can create or change schedules.</div>
      <Err e={list.error ?? agents.error ?? (d ? null : act.error)} />
      <div style={{ marginBottom: 10 }}><button className="btn" onClick={() => { act.clear(); setD(blank); }}>New schedule</button></div>
      {(list.data ?? []).map((s: any) => (
        <div className="card" key={s.id}>
          <b>{s.name}</b> <span className="dim">→ {name(s.agentId)} · every {s.intervalMinutes} min</span> <Pill v={s.enabled ? "Running" : "Cancelled"} />
          <div className="mono">{s.prompt}</div>
          <div className="dim">next {s.enabled ? when(s.nextRunAt) : "paused"} · last {when(s.lastRunAt)} {s.enabled && <Countdown at={s.nextRunAt} everyMin={s.intervalMinutes} />}</div>
          <div className="gap">
            <button className="btn" onClick={() => act.run(async () => { await post(`/schedules/${s.id}/run`); list.reload(); })}>Run now</button>{" "}
            <button className="btn ghost" onClick={() => { act.clear(); setD({ id: s.id, name: s.name, agentId: s.agentId, prompt: s.prompt, intervalMinutes: s.intervalMinutes, enabled: s.enabled }); }}>Edit</button>{" "}
            <button className="btn ghost" onClick={() => act.run(async () => { await put(`/schedules/${s.id}`, { name: s.name, agentId: s.agentId, prompt: s.prompt, intervalMinutes: s.intervalMinutes, enabled: !s.enabled }); list.reload(); })}>{s.enabled ? "Pause" : "Resume"}</button>{" "}
            <button className="btn ghost" onClick={() => { if (confirm(`Delete schedule "${s.name}"?`)) void act.run(async () => { await del(`/schedules/${s.id}`); list.reload(); }); }}>Delete</button>
          </div>
        </div>
      ))}
      {list.data?.length === 0 && <div className="dim">No schedules yet.</div>}
      {d && (
        <Modal title={d.id ? `Edit schedule: ${d.name || "…"}` : "New schedule"} onClose={() => setD(null)} closeOnBackdrop={false}
          footer={<><span className="grow" /><button className="btn ghost" onClick={() => setD(null)}>Cancel</button>
            <button className="btn" disabled={act.busy || !d.name || !d.agentId || !d.prompt} onClick={save}>{d.id ? "Save" : "Create"}</button></>}>
          <Err e={act.error} />
          <input className="wide" placeholder="Name" value={d.name} onChange={(e) => setD({ ...d, name: e.target.value })} />
          <div className="gap"><select value={d.agentId} onChange={(e) => setD({ ...d, agentId: e.target.value })}>
            <option value="">Choose a General agent…</option>
            {general.map((a) => <option key={a.id} value={a.id}>{a.name} ({a.model})</option>)}
          </select> every <input type="number" min={5} value={d.intervalMinutes} onChange={(e) => setD({ ...d, intervalMinutes: Number(e.target.value) })} style={{ width: 80 }} /> minutes</div>
          <textarea className="wide gap" rows={4} placeholder="Prompt" value={d.prompt} onChange={(e) => setD({ ...d, prompt: e.target.value })} />
        </Modal>
      )}
    </>
  );
}
