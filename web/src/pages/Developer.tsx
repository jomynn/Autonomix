import { useEffect, useRef, useState } from "react";
import { get, post } from "../api";
import { Err, Modal, Pill, useAction, useLoad, when } from "../ui";
import type { Live } from "../App";
import { href, navigate, type Route } from "../router";
import { TeamFlow } from "./Teams";

export function Developer({ live, route }: { live: Live; route: Route }) {
  const titleBox = useRef<HTMLInputElement>(null);
  const projects = useLoad(() => get("/projects"), []);
  const items = useLoad(() => get("/work-items"), [live.tick]);
  const settings = useLoad(() => get("/settings"), []);
  const agents = useLoad(() => get("/agents"), []);
  const teams = useLoad(() => get("/teams"), []);
  // The address holds the selection: /developer/<workItemId>, or /developer/new for the new-item form.
  const sub = route.sub[0] ?? null;
  const sel = sub && sub !== "new" ? sub : null;
  const setSel = (id: string | null) => navigate(href("Developer", [id]));
  const [p, setP] = useState({ name: "", repoPath: "", baseRef: "main", verifyProfile: "" });
  const cfg = useLoad(() => get("/settings/configuration").catch(() => null), []);
  const [w, setW] = useState({ projectId: "", title: "", prompt: "", writeRoots: "src", developerAgentId: "", reviewerAgentId: "", teamId: "" });
  const act = useAction();
  const [addingProject, setAddingProject] = useState(false);
  const teamParam = route.query.get("team");
  useEffect(() => {      // returning from the team designer: /developer/new?team=<id> selects that team
    if (teamParam && (teams.data ?? []).some((t: any) => t.id === teamParam)) setW((x) => ({ ...x, teamId: teamParam, developerAgentId: "", reviewerAgentId: "" }));
  }, [teamParam, teams.data]);
  useEffect(() => {
    if (sub === "new") setTimeout(() => titleBox.current?.focus(), 50);
  }, [sub, route.path]);

  const devAgents = (agents.data ?? []).filter((a: any) => a.role === "Developer");
  const revAgents = (agents.data ?? []).filter((a: any) => a.role === "Reviewer");
  const roots: string[] = settings.data?.allowedRepositoryRoots ?? [];
  const profiles: string[] = (settings.data?.runProfiles ?? []).map((x: any) => x.id);

  return (
    <>
      <h2>Developer</h2>
      <Err e={(sub === "new" || addingProject ? null : act.error) ?? projects.error ?? items.error} />
      <div className="banner">The Developer works on a separate git worktree and branch. The platform runs the tests itself. Nothing is committed, pushed or merged: you decide.</div>
      <div className="row" style={{ alignItems: "flex-start" }}>
        <div className="grow" style={{ minWidth: 340 }}>
          <h3>Projects</h3>
          {(projects.data ?? []).map((x: any) => <div className="card" key={x.id}><b>{x.name}</b> <span className="dim mono">{x.repoPath} · {x.baseRef} · {x.verifyProfile}</span></div>)}
          <div className="row"><button className="btn" onClick={() => { act.clear(); setSel("new"); }}>New work item</button><button className="btn ghost" onClick={() => { act.clear(); setAddingProject(true); }}>Add a project</button></div>
          <h3>Work items</h3>
          {(items.data ?? []).map((x: any) => (
            <div className="card row" key={x.id} onClick={() => setSel(x.id)} style={{ cursor: "pointer", outline: sel === x.id ? "1px solid var(--accent)" : "none" }}>
              <span className="grow">{x.title}</span><Pill v={x.status} /></div>
          ))}
        </div>
        <div className="grow" style={{ minWidth: 420 }}>{sel ? <Detail id={sel} live={live} /> : <div className="dim">Select a work item.</div>}</div>
      </div>
      {addingProject && (
        <Modal title="Add a project" onClose={() => setAddingProject(false)} closeOnBackdrop={false}
          footer={<><span className="grow" /><button className="btn ghost" onClick={() => setAddingProject(false)}>Cancel</button>
            <button className="btn" disabled={act.busy} onClick={() => act.run(async () => { await post("/projects", p); await projects.reload(); setAddingProject(false); })}>Add project</button></>}>
          <Err e={act.error} />
          <div className="dim">Repository must be inside: {roots.join(", ")}</div>
          <div className="row gap"><input placeholder="name" value={p.name} onChange={(e) => setP({ ...p, name: e.target.value })} />
            <input placeholder="base ref" value={p.baseRef} onChange={(e) => setP({ ...p, baseRef: e.target.value })} />
            <select value={p.verifyProfile} onChange={(e) => setP({ ...p, verifyProfile: e.target.value })}><option value="">verify profile…</option>{profiles.map((x) => <option key={x}>{x}</option>)}</select></div>
          <input className="wide mono gap" placeholder="absolute path of the disposable repository" value={p.repoPath} onChange={(e) => setP({ ...p, repoPath: e.target.value })} />
        </Modal>
      )}
      {sub === "new" && (
        <Modal wide title="New work item" onClose={() => { act.clear(); setSel(null); }} closeOnBackdrop={false}
          footer={<><span className="grow" /><button className="btn ghost" onClick={() => { act.clear(); setSel(null); }}>Cancel</button>
            <button className="btn" disabled={act.busy || !w.projectId || !w.title || !w.prompt} onClick={() => act.run(async () => {
                const wi = await post("/work-items", { ...w, developerAgentId: w.developerAgentId || null, reviewerAgentId: w.reviewerAgentId || null, teamId: w.teamId || null, writeRoots: w.writeRoots.split(",").map((s) => s.trim()) });
                await items.reload(); setSel(wi.id);
              })}>Create</button></>}>
          <Err e={act.error} />
          <div className="row"><select value={w.projectId} onChange={(e) => { const src = cfg.data?.projectSources?.find((s: any) => s.projectId === e.target.value); setW({ ...w, projectId: e.target.value, writeRoots: src?.writeRoots?.length ? src.writeRoots.join(", ") : w.writeRoots }); }}><option value="">project…</option>{(projects.data ?? []).map((x: any) => <option key={x.id} value={x.id}>{x.name}</option>)}</select>
            <input ref={titleBox} className="grow" placeholder="title" value={w.title} onChange={(e) => setW({ ...w, title: e.target.value })} /></div>
          <textarea className="gap" placeholder="What should change? Be specific." value={w.prompt} onChange={(e) => setW({ ...w, prompt: e.target.value })} />
          <div className="row gap">
            <label className="dim">Team <select value={w.teamId} onChange={(e) => setW({ ...w, teamId: e.target.value, developerAgentId: "", reviewerAgentId: "" })}>
              <option value="">none: choose agents below</option>{(teams.data ?? []).map((t: any) => <option key={t.id} value={t.id}>{t.name} ({t.reviewerAgentIds.length} reviewer{t.reviewerAgentIds.length > 1 ? "s" : ""})</option>)}</select></label>
            {w.teamId && <a className="small" href={href("Teams", [w.teamId], { return: "developer" })} onClick={(e) => { e.preventDefault(); navigate(href("Teams", [w.teamId], { return: "developer" })); }}>Edit this team</a>}
            <a className="small" href={href("Teams", ["new"], { return: "developer" })} onClick={(e) => { e.preventDefault(); navigate(href("Teams", ["new"], { return: "developer" })); }}>+ Design a new team</a>
          </div>
          {w.teamId && (teams.data ?? []).find((t: any) => t.id === w.teamId) && <TeamFlow team={(teams.data ?? []).find((t: any) => t.id === w.teamId)} agents={agents.data ?? []} />}
          {!w.teamId && <div className="row gap">
            <label className="dim">Developer <select value={w.developerAgentId} onChange={(e) => setW({ ...w, developerAgentId: e.target.value })}>
              <option value="">default (agent named Developer)</option>{devAgents.map((a: any) => <option key={a.id} value={a.id}>{a.name} · {a.model}</option>)}</select></label>
            <label className="dim">Reviewer <select value={w.reviewerAgentId} onChange={(e) => setW({ ...w, reviewerAgentId: e.target.value })}>
              <option value="">default (agent named Reviewer)</option>{revAgents.map((a: any) => <option key={a.id} value={a.id}>{a.name} · {a.model}</option>)}</select></label>
          </div>}
          <div className="row gap"><label className="dim">folders the Developer may write (comma separated) <input value={w.writeRoots} onChange={(e) => setW({ ...w, writeRoots: e.target.value })} /></label>
          </div>
        </Modal>
      )}
    </>
  );
}

function Detail({ id, live }: { id: string; live: Live }) {
  const wi = useLoad(() => get("/work-items/" + id), [id, live.tick]);
  const agents = useLoad(() => get("/agents"), []);
  const diff = useLoad(() => get(`/work-items/${id}/diff`).catch(() => null), [id, live.tick, wi.data?.status]);
  const evidence = useLoad(() => (wi.data?.developerTaskId ? get(`/evidence?take=60&taskId=${wi.data.developerTaskId}`) : Promise.resolve([])), [wi.data?.developerTaskId, live.tick]);
  const [note, setNote] = useState("");
  const act = useAction();
  const x = wi.data;
  if (!x) return <Err e={wi.error} />;
  const report = x.verificationJson ? JSON.parse(x.verificationJson) : null;
  const chain: string[] | null = x.reviewerChainJson ? JSON.parse(x.reviewerChainJson) : null;
  const reviews: any[] = x.reviewsJson ? JSON.parse(x.reviewsJson) : [];
  const audit = x.auditJson ? JSON.parse(x.auditJson) : null;
  const auditCurrent = !!audit && !!diff.data && audit.diffSha === diff.data.sha;
  const call = (path: string, body?: unknown) => act.run(async () => { await post(`/work-items/${id}/${path}`, body); await wi.reload(); });
  const busyStates = ["Developing", "Verifying", "Reviewing"];
  return (
    <>
      <Err e={act.error} />
      <div className="card">
        <div className="row"><b className="grow">{x.title}</b><Pill v={x.status} /></div>
        <div className="dim mono">branch {x.branch} · base {x.baseCommit.slice(0, 10)}</div>
        <div className="dim">Developer: {agentLabel(agents.data, x.developerAgentId, "Developer")} · {chain ? "Reviewers: " + chain.map((id: string) => agentLabel(agents.data, id, "")).join(" → ") : "Reviewer: " + agentLabel(agents.data, x.reviewerAgentId, "Reviewer")}</div>
        <div className="gap" style={{ whiteSpace: "pre-wrap" }}>{x.prompt}</div>
        {x.note && <div className="banner gap">{x.note}</div>}
        <div className="row gap">
          <button className="btn" disabled={act.busy || !["Created", "NeedsWork", "Failed"].includes(x.status)} onClick={() => call("start")}>{x.status === "Created" ? "Start Developer" : "Run Developer again"}</button>
          <button className="btn ghost" disabled={act.busy || busyStates.includes(x.status) || x.status === "Created"} onClick={() => call("verify")}>Re-run verification</button>
          <button className="btn ghost" disabled={act.busy || busyStates.includes(x.status) || !x.verificationPassed} onClick={() => call("review")}>Request review</button>
        </div>
      </div>

      <h3>Verification <span className="dim">(run by the platform, not the agent)</span></h3>
      <div className="card">{report ? (<>
        <div className="row">{x.verificationPassed ? <span className="pill ok">passed</span> : <span className="pill bad">not passed</span>}
          <span className="mono">{report.passed} passed · {report.failed} failed · {report.skipped} skipped · {report.total} total</span></div>
        {report.failures?.length > 0 && <ul>{report.failures.map((f: string) => <li key={f}>{f}</li>)}</ul>}
        <details><summary className="dim">test output</summary><pre>{report.outputTail}</pre></details>
      </>) : <span className="dim">Not run yet.</span>}</div>

      <h3>Diff</h3>
      <div className="card">{diff.data?.files.length ? (<>
        <div className="mono dim">{diff.data.files.join(", ")}</div>
        <pre className="diff">{diff.data.patch.split("\n").map((l: string, i: number) => <div key={i} className={l.startsWith("+") && !l.startsWith("+++") ? "add" : l.startsWith("-") && !l.startsWith("---") ? "del" : l.startsWith("@@") ? "hunk" : ""}>{l || " "}</div>)}</pre>
        {diff.data.truncated && <div className="dim">diff truncated</div>}
      </>) : <span className="dim">No changes.</span>}</div>

      <h3>Review <span className="dim">(advisory)</span></h3>
      <div className="card">{reviews.length > 0 ? reviews.map((r: any, i: number) => (
        <div key={r.taskId} style={{ marginBottom: 8 }}>
          <b>{chain && chain.length > 1 ? `Reviewer ${i + 1} of ${chain.length}: ` : ""}{r.agentName}</b> <span className="dim mono">{r.model}</span> <Pill v={r.verdict} /> <span>{r.summary}</span>
          {r.findings && <pre>{r.findings}</pre>}</div>
      )) : x.reviewVerdict ? (<><Pill v={x.reviewVerdict} /> <span>{x.reviewSummary}</span>{x.reviewFindings && <pre>{x.reviewFindings}</pre>}</>)
        : <span className="dim">{x.status === "Reviewing" ? "Review in progress…" : "No review yet."}</span>}
        {chain && chain.length > 1 && reviews.length > 0 && reviews.length < chain.length && x.status === "Reviewing" && <div className="dim">{chain.length - reviews.length} more reviewer(s) to go. Reviewers are not shown each other's opinions.</div>}</div>

      <h3>Local audit <span className="dim">(before merge, on this machine)</span></h3>
      <div className="card">
        {audit ? (<>
          <div className="row">{audit.passed ? <span className="pill ok">passed</span> : <span className="pill bad">failed</span>}
            {!auditCurrent && <span className="pill warn">the diff changed since this audit</span>}
            <span className="dim grow">model {audit.model} · {Math.round(audit.ms / 100) / 10}s · {when(audit.at)}</span></div>
          <table className="gap"><tbody>{audit.checks.map((c: any) => (
            <tr key={c.name}><td><b>{c.name}</b></td><td><span className={"pill " + (c.status === "pass" ? "ok" : c.status === "fail" ? "bad" : "warn")}>{c.status}</span></td>
              <td>{c.summary}{c.details.length > 0 && <details><summary className="dim">{c.details.length} detail(s)</summary><pre style={{ whiteSpace: "pre-wrap" }}>{c.details.join("\n")}</pre></details>}</td></tr>
          ))}</tbody></table>
        </>) : <div className="dim">Not run yet. Checks: verification of this exact diff, secrets in added lines, changed dependencies (read them), and a security review by a local model. The model's pass is a claim; it can only block.</div>}
        <div className="row gap"><button className="btn" disabled={act.busy || x.status !== "ReadyForOwner" || !!x.ownerDecision} onClick={() => call("audit")}>{audit ? "Run audit again" : "Run local audit"}</button>
          {x.status !== "ReadyForOwner" && <span className="dim">The audit runs once verification and review have passed.</span>}</div>
      </div>

      <h3>Owner decision</h3>
      <div className="card">
        {x.ownerDecision ? <><Pill v={x.ownerDecision} /> <span className="dim">{x.ownerNote}</span></> : (<>
          <div className="dim">Accepting records your decision. It does not merge anything. Merge the branch yourself in git when you are satisfied.</div>
          <input className="wide gap" placeholder="note (optional)" value={note} onChange={(e) => setNote(e.target.value)} />
          <div className="row gap"><button className="btn ok" disabled={act.busy || x.status !== "ReadyForOwner"} onClick={() => call("owner-decision", { accept: true, note })}>Accept</button>
            <button className="btn bad" disabled={act.busy || busyStates.includes(x.status)} onClick={() => call("owner-decision", { accept: false, note })}>Reject</button>
            {x.status !== "ReadyForOwner" ? <span className="dim">Accept needs verification passed and a passing review of the same diff.</span>
              : !(audit?.passed && auditCurrent) && <span className="dim">Accept also needs a passed local audit of the current diff.</span>}</div></>)}
      </div>

      <h3>Developer evidence</h3>
      <table><tbody>{(evidence.data ?? []).map((e: any) => <tr key={e.id}><td className={"kind-" + e.kind}>{e.kind}</td><td>{e.type}</td><td className="dim">{when(e.at)}</td></tr>)}</tbody></table>
    </>
  );
}

function agentLabel(agents: any[] | null, id: string | null, fallbackName: string) {
  const a = (agents ?? []).find((x: any) => (id ? x.id === id : x.name === fallbackName));
  return a ? `${a.name} (${a.model})` : id ? "unknown agent" : fallbackName + " (default)";
}
