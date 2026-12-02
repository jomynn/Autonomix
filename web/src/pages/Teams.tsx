import { useEffect, useMemo, useState } from "react";
import { href, navigate, type Route } from "../router";
import { del, get, post, put } from "../api";
import { Err, useAction, useLoad } from "../ui";
import { TeamDiagram } from "./TeamDiagram";
import { setQuery } from "../router";

/* Team designer. A team is a saved line-up: one Developer-role agent and 1 to 3 Reviewer-role agents in order.
   The pipeline shape is fixed by the platform: Develop → Verify (platform tests) → reviewers in order → you. The designer
   only lets you place agents where the server accepts them, and the server checks the same rules again on save. */

type Draft = { id?: string; name: string; description: string; developerAgentId: string; reviewerAgentIds: string[] };
type Drag = { agentId: string; from?: number };          // from = reviewer position when moving a node already on the canvas
const MAX = 3;
const blank: Draft = { name: "", description: "", developerAgentId: "", reviewerAgentIds: [] };

/* Model identity: the validated categorical set, assigned by model name in a fixed order. A fifth model and beyond fold into grey
   ("other") rather than a generated hue; the model name is always printed beside the dot. */
const MODEL_COLOURS = ["#7c5cff", "#e0509a", "#12a594", "#f08c2e"];
export function useModelColour(agents: any[]) {
  const models = useMemo(() => Array.from(new Set(agents.map((a) => a.model))).sort(), [agents]);
  return (m?: string) => { const i = m ? models.indexOf(m) : -1; return i >= 0 && i < MODEL_COLOURS.length ? MODEL_COLOURS[i] : "#6b7686"; };
}

function warningsFor(t: Draft, by: (id: string) => any) {
  const w: string[] = [];
  const dm = by(t.developerAgentId)?.model;
  t.reviewerAgentIds.forEach((id) => { if (dm && by(id)?.model === dm) w.push(`${by(id)?.name} uses the developer's model (${dm}), so it may share the developer's blind spots.`); });
  const models = t.reviewerAgentIds.map((id) => by(id)?.model);
  if (new Set(models).size < models.length) w.push("Two reviewers use the same model, which adds little independence.");
  return w;
}

/** A compact, read-only picture of a team's pipeline. Also used on the Developer page. */
export function TeamFlow({ team, agents }: { team: { developerAgentId: string; reviewerAgentIds: string[] }; agents: any[] }) {
  const colour = useModelColour(agents);
  const by = (id: string) => agents.find((a) => a.id === id);
  const node = (id: string, role: string) => {
    const a = by(id);
    return <span className={"mini-node " + role} title={a ? `${a.name} · ${a.model}` : "missing agent"}><i style={{ background: colour(a?.model) }} />{a?.name ?? "?"}</span>;
  };
  return (
    <div className="mini-flow" aria-label="Team pipeline">
      {node(team.developerAgentId, "dev")}<span className="mini-arrow">→</span>
      <span className="mini-node fixed">🔒 Verify</span>
      {team.reviewerAgentIds.map((id) => <span key={id} className="mini-pair"><span className="mini-arrow">→</span>{node(id, "rev")}</span>)}
      <span className="mini-arrow">→</span><span className="mini-node fixed you">✋ You</span>
    </div>
  );
}

export function Teams({ route }: { route: Route }) {
  const teams = useLoad(() => get("/teams"), []);
  const agents = useLoad(() => get("/agents"), []);
  const toolList = useLoad(() => get("/tools"), []);
  const settings = useLoad(() => get("/settings"), []);
  const [d, setD] = useState<Draft | null>(null);
  const [drag, setDrag] = useState<Drag | null>(null);
  const [over, setOver] = useState<string | null>(null);
  const [q, setQ] = useState("");
  const act = useAction();
  const all: any[] = agents.data ?? [];
  const by = (id: string) => all.find((a) => a.id === id);
  const colour = useModelColour(all);
  const diagram = (t: { name?: string; developerAgentId: string; reviewerAgentIds: string[] }) =>
    <TeamDiagram team={t} agents={all} tools={toolList.data ?? []} profiles={settings.data?.runProfiles ?? []} />;
  const view = route.query.get("view") === "diagram" ? "diagram" : "cards";

  // The address holds the editor: /teams/new (optionally ?from=<id> to duplicate) or /teams/<id>; ?return=developer goes back there.
  const sub = route.sub[0] ?? null;
  const from = route.query.get("from");
  const ret = route.query.get("return");
  useEffect(() => {
    if (!sub) { setD(null); return; }
    if (sub === "new") {
      const src = from ? (teams.data ?? []).find((x: any) => x.id === from) : null;
      setD((x) => (x && !x.id ? x : src ? { name: src.name + " copy", description: src.description, developerAgentId: src.developerAgentId, reviewerAgentIds: [...src.reviewerAgentIds] } : { ...blank }));
      return;
    }
    const found = (teams.data ?? []).find((x: any) => x.id === sub);
    if (found) setD((x) => (x?.id === found.id ? x : { id: found.id, name: found.name, description: found.description, developerAgentId: found.developerAgentId, reviewerAgentIds: [...found.reviewerAgentIds] }));
  }, [sub, from, teams.data]); // eslint-disable-line react-hooks/exhaustive-deps
  const missing = !!sub && sub !== "new" && teams.data && !teams.data.some((x: any) => x.id === sub);
  const close = (savedId?: string) => navigate(ret === "developer" ? href("Developer", ["new"], { team: savedId ?? null }) : href("Teams"));

  // ---- placing agents (drag or click); every path goes through these three functions
  const setDev = (id: string) => d && setD({ ...d, developerAgentId: id });
  const placeReviewer = (id: string, at: number, fromPos?: number) => {
    if (!d) return;
    const list = [...d.reviewerAgentIds];
    if (fromPos !== undefined) { list.splice(fromPos, 1); list.splice(at > fromPos ? at - 1 : at, 0, id); }
    else if (list.includes(id)) return;
    else if (list.length < MAX) list.splice(at, 0, id);
    else list[Math.min(at, MAX - 1)] = id;                        // full: dropping on a node replaces it
    setD({ ...d, reviewerAgentIds: list });
  };
  const removeReviewer = (i: number) => d && setD({ ...d, reviewerAgentIds: d.reviewerAgentIds.filter((_, j) => j !== i) });

  const dragRole = drag ? by(drag.agentId)?.role : null;
  const zone = (key: string, accepts: boolean, onDrop: () => void) => ({
    onDragOver: (e: React.DragEvent) => { if (accepts) { e.preventDefault(); e.dataTransfer.dropEffect = "move"; setOver(key); } },
    onDragLeave: () => setOver((o) => (o === key ? null : o)),
    onDrop: (e: React.DragEvent) => { e.preventDefault(); if (accepts) onDrop(); setDrag(null); setOver(null); },
  });
  const startDrag = (g: Drag) => (e: React.DragEvent) => { e.dataTransfer.setData("text/plain", g.agentId); e.dataTransfer.effectAllowed = "move"; setDrag(g); };
  const endDrag = () => { setDrag(null); setOver(null); };

  const save = () => act.run(async () => {
    if (!d) return;
    const body = { name: d.name, description: d.description, developerAgentId: d.developerAgentId, reviewerAgentIds: d.reviewerAgentIds };
    const t = d.id ? await put("/teams/" + d.id, body) : await post("/teams", body);
    await teams.reload(); close(t?.id ?? d.id);
  });
  const remove = (id: string, name: string) => {
    if (confirm(`Delete team "${name}"? Work items already made from it keep their members.`))
      act.run(async () => { await del("/teams/" + id); await teams.reload(); navigate(href("Teams")); });
  };

  // ---- editor
  if (d) {
    const warnings = warningsFor(d, by);
    const problems = [!d.name.trim() && "Give the team a name.", !d.developerAgentId && "Place a Developer agent.", d.reviewerAgentIds.length === 0 && "Place at least one Reviewer."].filter(Boolean) as string[];
    const inTeam = new Set([d.developerAgentId, ...d.reviewerAgentIds]);
    const models = new Set([d.developerAgentId, ...d.reviewerAgentIds].filter(Boolean).map((id) => by(id)?.model));
    const people = [d.developerAgentId, ...d.reviewerAgentIds].filter(Boolean).length;
    const match = (a: any) => !q || (a.name + " " + a.model).toLowerCase().includes(q.toLowerCase());
    const card = (a: any) => {
      const used = inTeam.has(a.id);
      const isDev = a.role === "Developer";
      const full = !isDev && d.reviewerAgentIds.length >= MAX;
      return (
        <div key={a.id} className={"agent-card " + (isDev ? "dev" : "rev") + (used ? " used" : "")} draggable={!used || isDev}
          onDragStart={startDrag({ agentId: a.id })} onDragEnd={endDrag} title={used ? "Already in this team" : "Drag onto the canvas"}>
          <span className="ac-avatar" style={{ background: colour(a.model) }}>{a.name.charAt(0).toUpperCase()}</span>
          <div className="ac-body"><b>{a.name}</b><span className="ac-model"><i style={{ background: colour(a.model) }} />{a.model}</span></div>
          {used ? <span className="ac-tag">in team</span>
            : <button className="ac-add" aria-label={`Add ${a.name}`} disabled={full} title={full ? "Three reviewers already; remove one first" : isDev ? "Set as developer" : "Add as the next reviewer"}
                onClick={() => (isDev ? setDev(a.id) : placeReviewer(a.id, d.reviewerAgentIds.length))}>+</button>}
        </div>
      );
    };
    const agentNode = (id: string, role: "dev" | "rev", i?: number) => {
      const a = by(id);
      return (
        <div className={"fnode " + role} draggable={role === "rev"} onDragStart={role === "rev" ? startDrag({ agentId: id, from: i }) : undefined} onDragEnd={endDrag}>
          <div className="fn-role">{role === "dev" ? "Developer" : `Reviewer ${i! + 1}`}</div>
          <div className="fn-agent"><span className="ac-avatar" style={{ background: colour(a?.model) }}>{(a?.name ?? "?").charAt(0).toUpperCase()}</span>
            <div><b>{a?.name ?? "missing agent"}</b><span className="ac-model"><i style={{ background: colour(a?.model) }} />{a?.model}</span></div></div>
          {role === "rev" && <div className="fn-tools">
            <button aria-label="Move earlier" disabled={i === 0} onClick={() => placeReviewer(id, i! - 1, i)}>←</button>
            <button aria-label="Move later" disabled={i === d.reviewerAgentIds.length - 1} onClick={() => placeReviewer(id, i! + 2, i)}>→</button>
            <button aria-label={`Remove ${a?.name}`} onClick={() => removeReviewer(i!)}>×</button></div>}
        </div>
      );
    };
    const gap = (at: number) => {
      const accepts = dragRole === "Reviewer" && (drag?.from !== undefined || d.reviewerAgentIds.length < MAX) && !(drag?.from !== undefined && (at === drag.from || at === drag.from + 1));
      return <div key={"gap" + at} className={"fgap" + (accepts ? " live" : "") + (over === "gap" + at ? " over" : "")} {...zone("gap" + at, accepts, () => placeReviewer(drag!.agentId, at, drag!.from))}><span className="fconn" /></div>;
    };

    return (
      <>
        <div className="row"><h2 style={{ margin: 0 }}>{d.id ? `Edit team: ${d.name || "…"}` : "Design a team"}</h2><span className="grow" />
          {ret === "developer" && <span className="dim">Saving returns to the new work item</span>}</div>
        <Err e={act.error ?? teams.error ?? agents.error} />
        <div className="designer">
          <aside className="palette" aria-label="Agents">
            <input placeholder="Find an agent or model" value={q} onChange={(e) => setQ(e.target.value)} />
            <div className="pal-title"><i className="role-dot dev" /> Developers <span className="dim">drag to the Developer node</span></div>
            {all.filter((a) => a.role === "Developer" && match(a)).map(card)}
            {all.filter((a) => a.role === "Developer").length === 0 && <div className="dim">No Developer agents. Create one on the Agents page.</div>}
            <div className="pal-title"><i className="role-dot rev" /> Reviewers <span className="dim">drag between steps</span></div>
            {all.filter((a) => a.role === "Reviewer" && match(a)).map(card)}
            {all.filter((a) => a.role === "Reviewer").length === 0 && <div className="dim">No Reviewer agents. Create one on the Agents page.</div>}
            <a className="dim small" href={href("Agents", ["new"])} onClick={(e) => { e.preventDefault(); navigate(href("Agents", ["new"])); }}>+ Create an agent</a>
          </aside>

          <section className="canvas-wrap">
            <div className="row">
              <input className="grow" placeholder="Team name" value={d.name} maxLength={60} onChange={(e) => setD({ ...d, name: e.target.value })} />
              <input className="grow" placeholder="Description (optional)" value={d.description} maxLength={500} onChange={(e) => setD({ ...d, description: e.target.value })} />
            </div>
            <div className={"canvas" + (drag ? " dragging" : "")}>
              <div className={"fslot dev" + (dragRole === "Developer" ? " live" : "") + (over === "dev" ? " over" : "")} {...zone("dev", dragRole === "Developer", () => setDev(drag!.agentId))}>
                {d.developerAgentId ? agentNode(d.developerAgentId, "dev") : <div className="fnode empty dev"><div className="fn-role">Developer</div><span className="dim">Drop a Developer agent here</span></div>}
              </div>
              <span className="fconn" />
              <div className="fnode fixed verify"><div className="fn-role">🔒 Platform</div><b>Verify</b><span className="dim">runs the tests itself; cannot be removed</span></div>
              {gap(0)}
              {d.reviewerAgentIds.map((id, i) => (
                <div key={id} className="fpair">
                  <div className={"fslot rev" + (over === "rev" + i ? " over" : "")} {...zone("rev" + i, dragRole === "Reviewer" && drag?.from === undefined && d.reviewerAgentIds.length >= MAX, () => placeReviewer(drag!.agentId, i))}>
                    {agentNode(id, "rev", i)}
                  </div>
                  {gap(i + 1)}
                </div>
              ))}
              {d.reviewerAgentIds.length < MAX && (
                <div className={"fslot rev" + (dragRole === "Reviewer" && drag?.from === undefined ? " live" : "") + (over === "add" ? " over" : "")}
                  {...zone("add", dragRole === "Reviewer" && drag?.from === undefined, () => placeReviewer(drag!.agentId, d.reviewerAgentIds.length))}>
                  <div className="fnode empty rev"><div className="fn-role">Reviewer {d.reviewerAgentIds.length + 1}{d.reviewerAgentIds.length > 0 && " (optional)"}</div><span className="dim">Drop a Reviewer agent here</span></div>
                </div>
              )}
              <span className="fconn" />
              <div className="fnode fixed you"><div className="fn-role">🔒 Owner</div><b>✋ You</b><span className="dim">accept or reject; you merge</span></div>
            </div>
            <div className="dim small">Reviewers run in order and never see each other's opinions. Every reviewer must pass; a "revise" stops the chain.</div>

            <div className="checks">
              <div className={"check " + (problems.length ? "bad" : "ok")}>{problems.length ? "✖ " + problems.join(" ") : "✓ Ready to save"}</div>
              <div className={"check " + (models.size >= Math.min(people, 2) && warnings.length === 0 ? "ok" : "warn")}>
                {people === 0 ? "Independence: place agents to see it" : `Independence: ${models.size} model${models.size === 1 ? "" : "s"} across ${people} agent${people === 1 ? "" : "s"}`}</div>
              {warnings.map((w) => <div key={w} className="check warn">▲ {w}</div>)}
            </div>

            {d.developerAgentId && <details className="dg-preview" open>
              <summary>How this team runs</summary>
              {diagram(d)}
            </details>}

            <div className="row gap">
              <button className="btn" disabled={act.busy || problems.length > 0} onClick={save}>{d.id ? "Save changes" : "Create team"}</button>
              <button className="btn ghost" onClick={() => { act.clear(); close(); }}>Cancel</button>
              <span className="grow" />
              {d.id && <button className="btn ghost" onClick={() => remove(d.id!, d.name)}>Delete team</button>}
            </div>
          </section>
        </div>
      </>
    );
  }

  // ---- list
  return (
    <>
      <div className="row"><h2 style={{ margin: 0 }}>Teams</h2><span className="grow" />
        <div className="seg" role="group" aria-label="View">
          <button className={view === "cards" ? "on" : ""} onClick={() => setQuery({ view: null })}>Cards</button>
          <button className={view === "diagram" ? "on" : ""} onClick={() => setQuery({ view: "diagram" })}>Diagrams</button></div>
        <button className="btn" onClick={() => navigate(href("Teams", ["new"]))}>+ Design a team</button></div>
      <Err e={teams.error ?? agents.error ?? act.error} />
      <div className="banner gap">A team is a saved line-up. The pipeline is always: Developer, then platform verification, then each reviewer in order, then you. The two platform steps cannot be removed or skipped.</div>
      {missing && <div className="card dim">There is no team with id <code>{sub}</code>.</div>}
      {view === "diagram" && (teams.data ?? []).map((t: any) => (
        <div className="card dg-card" key={t.id}>
          <div className="row"><b>{t.name}</b><span className="dim grow">{t.description}</span>
            <button className="btn ghost" onClick={() => navigate(href("Teams", [t.id]))}>Edit</button></div>
          {diagram(t)}
        </div>
      ))}
      {view === "cards" && <div className="team-grid">
        {(teams.data ?? []).map((t: any) => {
          const w = warningsFor(t, by);
          return (
            <div className="card team-card" key={t.id}>
              <div className="row"><b>{t.name}</b><span className="pill">{t.reviewerAgentIds.length} reviewer{t.reviewerAgentIds.length > 1 ? "s" : ""}</span><span className="grow" />
                <button className="btn ghost" onClick={() => navigate(href("Teams", [t.id]))}>Edit</button>
                <button className="btn ghost" onClick={() => navigate(href("Teams", ["new"], { from: t.id }))}>Duplicate</button>
                <button className="btn ghost" onClick={() => remove(t.id, t.name)}>Delete</button></div>
              {t.description && <div className="dim">{t.description}</div>}
              <TeamFlow team={t} agents={all} />
              {w.map((x) => <div key={x} className="dim small">▲ {x}</div>)}
            </div>
          );
        })}
      </div>}
      {teams.data?.length === 0 && <div className="card dim">No teams yet. Without a team, a work item uses the default Developer and Reviewer, or the two agents you pick for it.</div>}
    </>
  );
}
