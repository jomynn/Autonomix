import { useEffect, useState } from "react";
import { href, navigate, type Route } from "../router";
import { del, get, post, put } from "../api";
import { Err, useAction, useLoad } from "../ui";

type Draft = { id?: string; name: string; description: string; developerAgentId: string; reviewerAgentIds: string[] };
type Drag = { kind: "dev" | "rev" | "move"; id: string; from?: number };
const MAX = 3;
const blank: Draft = { name: "", description: "", developerAgentId: "", reviewerAgentIds: [] };

export function Teams({ route }: { route: Route }) {
  const teams = useLoad(() => get("/teams"), []);
  const agents = useLoad(() => get("/agents"), []);
  const [d, setD] = useState<Draft | null>(null);
  const [drag, setDrag] = useState<Drag | null>(null);
  const act = useAction();

  // The address holds the editor: /teams/new or /teams/<id>. Opening, saving and cancelling change the address.
  const sub = route.sub[0] ?? null;
  useEffect(() => {
    if (!sub) { setD(null); return; }
    if (sub === "new") { setD((x) => (x && !x.id ? x : { ...blank })); return; }
    const found = (teams.data ?? []).find((x: any) => x.id === sub);
    if (found) setD((x) => (x?.id === found.id ? x : { id: found.id, name: found.name, description: found.description, developerAgentId: found.developerAgentId, reviewerAgentIds: found.reviewerAgentIds }));
  }, [sub, teams.data]); // eslint-disable-line react-hooks/exhaustive-deps
  const missing = !!sub && sub !== "new" && teams.data && !teams.data.some((x: any) => x.id === sub);
  const all: any[] = agents.data ?? [];
  const by = (id: string) => all.find((a) => a.id === id);
  const devs = all.filter((a) => a.role === "Developer");
  const revs = all.filter((a) => a.role === "Reviewer");

  const warnings = (t: Draft) => {
    const w: string[] = [];
    const dm = by(t.developerAgentId)?.model;
    t.reviewerAgentIds.forEach((id) => { if (dm && by(id)?.model === dm) w.push(`${by(id)?.name} uses the same model as the developer (${dm}), so it may share the developer's blind spots.`); });
    const models = t.reviewerAgentIds.map((id) => by(id)?.model);
    if (new Set(models).size < models.length) w.push("Two reviewers use the same model, which adds little independence.");
    return w;
  };

  const dropDev = () => { if (drag?.kind === "dev" && d) setD({ ...d, developerAgentId: drag.id }); setDrag(null); };
  const dropRev = (at: number) => {
    if (!d || !drag) return;
    const list = [...d.reviewerAgentIds];
    if (drag.kind === "rev" && !list.includes(drag.id) && list.length < MAX) list.splice(at, 0, drag.id);
    if (drag.kind === "move" && drag.from !== undefined) { list.splice(drag.from, 1); list.splice(at > drag.from ? at - 1 : at, 0, drag.id); }
    setD({ ...d, reviewerAgentIds: list }); setDrag(null);
  };

  const save = () => act.run(async () => {
    if (!d) return;
    const body = { name: d.name, description: d.description, developerAgentId: d.developerAgentId, reviewerAgentIds: d.reviewerAgentIds };
    if (d.id) await put("/teams/" + d.id, body); else await post("/teams", body);
    await teams.reload(); navigate(href("Teams"));
  });
  const remove = (id: string) => act.run(async () => { await del("/teams/" + id); await teams.reload(); });

  const chip = (a: any, g: Drag) => (
    <span key={a.id + g.kind} className={"chip " + (a.role === "Developer" ? "warn" : "ok")} draggable title={a.model}
      onDragStart={(e) => { e.dataTransfer.setData("text/plain", a.id); e.dataTransfer.effectAllowed = "move"; setDrag(g); }} onDragEnd={() => setDrag(null)}>
      {a.name} <span className="dim">{a.model}</span></span>
  );
  const slot = (cls: string, active: boolean, onDrop: () => void, children: React.ReactNode) => (
    <div className={"slot " + cls + (active ? " live" : "")} onDragOver={(e) => { if (active) e.preventDefault(); }} onDrop={(e) => { e.preventDefault(); onDrop(); }}>{children}</div>
  );

  return (
    <>
      <h2>Teams</h2>
      <Err e={teams.error ?? agents.error ?? act.error} />
      <div className="banner">A team is a saved line-up. The pipeline is always: Developer, then platform verification, then each reviewer in order, then you. The two platform steps cannot be removed or skipped.</div>

      {missing && <div className="card dim">There is no team with id <code>{sub}</code>.</div>}
      {!d && <button className="btn" onClick={() => navigate(href("Teams", ["new"]))}>New team</button>}
      {d && (
        <div className="card">
          <div className="row"><input placeholder="team name" value={d.name} onChange={(e) => setD({ ...d, name: e.target.value })} />
            <input className="grow" placeholder="description (optional)" value={d.description} onChange={(e) => setD({ ...d, description: e.target.value })} /></div>

          <h3>Pipeline <span className="dim">(drag agents from below into the slots)</span></h3>
          <div className="pipe">
            {slot("dev", drag?.kind === "dev", dropDev, d.developerAgentId
              ? <>{by(d.developerAgentId) ? <b>{by(d.developerAgentId).name}</b> : "?"}<div className="dim">{by(d.developerAgentId)?.model}</div></>
              : <span className="dim">Developer<br />drop here</span>)}
            <span className="arrow">→</span>
            <div className="slot fixed"><b>Verify</b><div className="dim">platform runs the tests<br />(fixed)</div></div>
            {Array.from({ length: Math.min(d.reviewerAgentIds.length + 1, MAX) }).map((_, i) => {
              const id = d.reviewerAgentIds[i];
              return <span key={i} className="pipe-item"><span className="arrow">→</span>
                {slot("rev", drag?.kind === "rev" || drag?.kind === "move", () => dropRev(i), id
                  ? <span draggable onDragStart={() => setDrag({ kind: "move", id, from: i })} onDragEnd={() => setDrag(null)} style={{ cursor: "grab" }}>
                      <b>{i + 1}. {by(id)?.name}</b><div className="dim">{by(id)?.model}</div>
                      <button className="x" onClick={() => setD({ ...d, reviewerAgentIds: d.reviewerAgentIds.filter((x) => x !== id) })}>remove</button></span>
                  : <span className="dim">Reviewer {i + 1}<br />drop here</span>)}</span>;
            })}
            <span className="arrow">→</span>
            <div className="slot fixed"><b>You ✋</b><div className="dim">accept or reject<br />(fixed)</div></div>
          </div>
          {warnings(d).map((w) => <div key={w} className="banner gap">⚠ {w}</div>)}

          <h3>Agents</h3>
          <div className="pal-row"><b>Developers</b>{devs.map((a) => chip(a, { kind: "dev", id: a.id }))}</div>
          <div className="pal-row"><b>Reviewers</b>{revs.map((a) => chip(a, { kind: "rev", id: a.id }))}</div>
          <div className="dim">Reviewers run one after another and are not shown each other's opinions. Every reviewer must pass.</div>

          <div className="row gap"><button className="btn" disabled={act.busy || !d.name.trim() || !d.developerAgentId || d.reviewerAgentIds.length === 0} onClick={save}>Save team</button>
            <button className="btn ghost" onClick={() => { act.clear(); navigate(href("Teams")); }}>Cancel</button></div>
        </div>
      )}

      {(teams.data ?? []).map((t: any) => {
        const asDraft: Draft = { id: t.id, name: t.name, description: t.description, developerAgentId: t.developerAgentId, reviewerAgentIds: t.reviewerAgentIds };
        return (
          <div className="card" key={t.id}>
            <div className="row"><b>{t.name}</b><span className="dim grow">{t.description}</span>
              <button className="btn ghost" onClick={() => navigate(href("Teams", [t.id]))}>Edit</button>
              <button className="btn ghost" onClick={() => { if (confirm(`Delete team "${t.name}"? Work items already made from it keep their members.`)) void remove(t.id); }}>Delete</button></div>
            <div className="gap mono">{by(t.developerAgentId)?.name ?? "?"} → verify → {t.reviewerAgentIds.map((id: string) => by(id)?.name ?? "?").join(" → ")} → you</div>
            {warnings(asDraft).map((w) => <div key={w} className="dim">⚠ {w}</div>)}
          </div>
        );
      })}
      {teams.data?.length === 0 && !d && <div className="card dim">No teams yet. Without a team, a work item uses the default Developer and Reviewer, or the two agents you pick for it.</div>}
    </>
  );
}
