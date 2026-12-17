import { useEffect, useState } from "react";
import { ApiError, get, post, put } from "../api";
import { Err, useLoad } from "../ui";

type Report = { valid: boolean; roots: PathReport[]; workspaceRoot: PathReport | null; errors: string[]; warnings: string[]; changes: { field: string; before: any; after: any }[] };
type PathReport = { input: string; canonical: string | null; exists: boolean; kind: string; writable: boolean; freeBytes: number | null; willCreate: boolean; errors: string[]; warnings: string[] };

const label: Record<string, string> = {
  AllowedRepositoryRoots: "Allowed repository roots", "Workspace:DefaultRoot": "Default workspace root",
  "Workspace:Strategy": "Workspace strategy", "Workspace:ExecutionMode": "Execution mode",
};
const show = (v: any) => (Array.isArray(v) ? (v.length ? v.join(", ") : "(none)") : String(v ?? "(none)"));

/** The state of one setting, in the words the Owner sees. */
function StateBadges({ f }: { f: any }) {
  return (<span className="row" style={{ gap: 6, display: "inline-flex" }}>
    {f.overridden && <span className="pill warn" title="An environment variable or command-line argument sets this. It wins over anything saved here.">Environment Override</span>}
    {f.pendingRestart && <span className="pill warn" title="Saved, but the running application still uses the older value.">Pending Restart</span>}
    {f.saved != null && !f.pendingRestart && !f.overridden && <span className="pill info">Saved</span>}
    {!f.pendingRestart && <span className="pill ok">Active</span>}
  </span>);
}

export function OwnerConfig() {
  const { data: cfg, error, reload } = useLoad(() => get("/settings/configuration"), []);
  const [roots, setRoots] = useState<string[]>([]);
  const [ws, setWs] = useState({ defaultRoot: "", strategy: "", executionMode: "" });
  const [report, setReport] = useState<Report | null>(null);
  const [confirming, setConfirming] = useState(false);
  const [msg, setMsg] = useState<{ ok: boolean; text: string } | null>(null);
  const [err, setErr] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);

  // What the form starts from: the saved value, but an environment override wins, so its saved copy is never sent back.
  const start = (x: any) => (x.overridden ? x.effective : x.saved ?? x.effective);
  const reset = (c: any) => {
    const f = c.fields;
    setRoots([...start(f.allowedRepositoryRoots)]);
    setWs({ defaultRoot: start(f.workspaceDefaultRoot), strategy: start(f.workspaceStrategy), executionMode: start(f.executionMode) });
    setReport(null); setConfirming(false);
  };
  useEffect(() => { if (cfg) reset(cfg); }, [cfg]); // eslint-disable-line react-hooks/exhaustive-deps

  if (error) return <Err e={error} />;
  if (!cfg) return null;
  const f = cfg.fields;
  const body = (confirm: boolean) => ({ revision: cfg.revision, confirm, allowedRepositoryRoots: f.allowedRepositoryRoots.overridden ? undefined : roots.map((r) => r.trim()), workspace: ws });
  const dirty = JSON.stringify(roots) !== JSON.stringify(start(f.allowedRepositoryRoots))
    || ws.defaultRoot !== start(f.workspaceDefaultRoot) || ws.strategy !== start(f.workspaceStrategy)
    || ws.executionMode !== start(f.executionMode);

  const run = async (fn: () => Promise<void>) => { setBusy(true); setErr(null); setMsg(null); try { await fn(); } catch (e) { setErr(e); if (e instanceof ApiError && e.data?.report) setReport(e.data.report); if (e instanceof ApiError && e.code === "revision_conflict") { setConfirming(false); await reload(); setMsg({ ok: false, text: "The configuration changed elsewhere. It was reloaded and your edits were discarded; make them again." }); } } finally { setBusy(false); } };
  const validate = () => run(async () => { setReport(await post("/settings/configuration/validate", body(false))); setConfirming(false); });
  const review = () => run(async () => {
    const r: Report = await post("/settings/configuration/validate", body(false));
    setReport(r);
    if (r.valid && r.changes.length > 0) setConfirming(true); else setConfirming(false);
    if (r.valid && r.changes.length === 0) setMsg({ ok: true, text: "Nothing to save: no value differs from what is saved." });
  });
  const save = () => run(async () => {
    const res = await put("/settings/configuration", body(true));
    setMsg({ ok: true, text: res.status === "saved" ? (res.restartRequired ? "Saved. Restart Autonomix to apply it (scripts/stop.sh, then scripts/run.sh); the running application still uses the old values." : "Saved.") : "Nothing changed." });
    setConfirming(false); await reload();
  });
  const rootReport = (i: number) => report?.roots[i];

  return (<>
    <h3>Repository access</h3>
    <div className="card">
      <b>Allowed repository roots</b> <StateBadges f={f.allowedRepositoryRoots} />
      <div className="dim">In force now (what the running application enforces):</div>
      {f.allowedRepositoryRoots.effective.map((r: string) => <div key={r} className="mono">{r}</div>)}
      <div className="dim">Source: {f.allowedRepositoryRoots.source}. Repositories are only registered strictly inside one of these folders. A source repository must stay outside all of them.</div>
      {f.allowedRepositoryRoots.overridden
        ? <div className="banner" style={{ marginTop: 10 }}>Set by an environment variable or command-line argument, so it cannot be edited here. Remove the override and restart to manage it from this page.</div>
        : (<div style={{ marginTop: 12 }}>
          <b>Roots (your saved list)</b>
          {roots.map((r, i) => (
            <div key={i} style={{ marginTop: 8 }}>
              <div className="row">
                <input className="grow mono" aria-label={`Repository root ${i + 1}`} value={r} placeholder="/absolute/path/to/a/folder" onChange={(e) => { setRoots(roots.map((x, j) => (j === i ? e.target.value : x))); setReport(null); }} />
                <button className="btn ghost" disabled={roots.length <= 1} onClick={() => { setRoots(roots.filter((_, j) => j !== i)); setReport(null); }}>Remove</button>
              </div>
              {rootReport(i) && <PathResult p={rootReport(i)!} />}
            </div>))}
          <div className="row gap"><button className="btn ghost" onClick={() => { setRoots([...roots, ""]); setReport(null); }}>Add root</button>
            <span className="dim">Type the absolute path. The server checks it (there is no browser file picker); a missing folder is created on save if its parent exists.</span></div>
        </div>)}
    </div>

    <h3>Workspace configuration</h3>
    <div className="card">
      <div className="row" style={{ alignItems: "flex-start" }}>
        <div className="grow">
          <b>Default workspace root</b> <StateBadges f={f.workspaceDefaultRoot} />
          <input className="mono" style={{ width: "100%", marginTop: 6 }} aria-label="Default workspace root" disabled={!f.workspaceDefaultRoot.editable} value={ws.defaultRoot} onChange={(e) => { setWs({ ...ws, defaultRoot: e.target.value }); setReport(null); }} />
          <div className="dim">In force now: <span className="mono">{f.workspaceDefaultRoot.effective}</span>. Disposable clones are made here; it must be a repository root or inside one.</div>
          {report?.workspaceRoot && <PathResult p={report.workspaceRoot} />}
        </div>
      </div>
      <div className="row gap">
        <label>Workspace strategy <StateBadges f={f.workspaceStrategy} /><br />
          <select aria-label="Workspace strategy" disabled={!f.workspaceStrategy.editable} value={ws.strategy} onChange={(e) => { setWs({ ...ws, strategy: e.target.value }); setReport(null); }}>
            {cfg.options.strategies.map((s: string) => <option key={s} value={s}>{s === "DisposableClone" ? "Disposable Clone" : s}</option>)}</select></label>
        <label>Default execution mode <StateBadges f={f.executionMode} /><br />
          <select aria-label="Default execution mode" disabled={!f.executionMode.editable} value={ws.executionMode} onChange={(e) => { setWs({ ...ws, executionMode: e.target.value }); setReport(null); }}>
            {cfg.options.executionModes.map((s: string) => <option key={s} value={s}>{s === "ControlledDevelopment" ? "Controlled Development" : s}</option>)}</select></label>
      </div>
      <div className="dim gap">Only one strategy and one mode exist, so the choice cannot weaken anything: agents write only inside a work item's worktree, verification is run by the platform, and you accept or reject.</div>
    </div>

    {report && report.errors.length > 0 && <div className="err"><b>Validation Failed</b>{report.errors.map((e, i) => <div key={i}>{e}</div>)}</div>}
    {report && !report.valid && report.errors.length === 0 && <div className="err"><b>Validation Failed</b> See the messages under the folders above.</div>}
    {report && report.warnings.map((w, i) => <div key={i} className="banner">{w}</div>)}
    <Err e={err} />
    {msg && <div className={msg.ok ? "banner" : "err"} role="status">{msg.text}</div>}

    {confirming && report && (
      <div className="card" role="alertdialog" aria-label="Confirm configuration change">
        <b>Confirm this change</b>
        <div className="dim">Changing repository access is high-impact. It is saved atomically, recorded in evidence, and applies after a restart.</div>
        {report.changes.map((c) => (<div key={c.field} style={{ marginTop: 6 }}>{label[c.field] ?? c.field}<div className="mono">before: {show(c.before)}</div><div className="mono">after: {show(c.after)}</div></div>))}
        <div className="row gap"><button className="btn" disabled={busy} onClick={save}>Confirm and save</button><button className="btn ghost" onClick={() => setConfirming(false)}>Back</button></div>
      </div>)}

    <div className="row">
      <button className="btn ghost" disabled={busy} onClick={validate}>Validate</button>
      <button className="btn" disabled={busy || !dirty || confirming} onClick={review}>Save changes…</button>
      <button className="btn ghost" disabled={busy || !dirty} onClick={() => { reset(cfg); setMsg(null); setErr(null); }}>Cancel changes</button>
      {!dirty && <span className="dim">No unsaved changes.</span>}
    </div>

    <h3>Configuration status</h3>
    <div className="card">
      <div>Saved configuration: {cfg.status.saved ? <>revision {cfg.revision}, <span className="mono">{cfg.status.file}</span></> : <span className="dim">nothing saved yet; the effective values come from appsettings and defaults</span>}</div>
      <div>Effective runtime configuration: {cfg.restartRequired ? <span className="pill warn">Pending Restart</span> : <span className="pill ok">Active, matches what is saved</span>}</div>
      <div>Last successful validation: {cfg.status.lastValidatedAt ? new Date(cfg.status.lastValidatedAt).toLocaleString() + (cfg.status.lastValidationOk ? "" : " (the latest check failed)") : <span className="dim">none yet</span>}</div>
      <div>Last configuration change: {cfg.status.lastChangeAt ? new Date(cfg.status.lastChangeAt).toLocaleString() : <span className="dim">none</span>}</div>
      {cfg.status.errors.map((e: string, i: number) => <div key={i} className="bad">{e}</div>)}
      <div className="dim gap">Where values come from, highest first:</div>
      {cfg.precedence.map((p: string) => <div key={p} className="dim">{p}</div>)}
    </div>
  </>);
}

function PathResult({ p }: { p: PathReport }) {
  return (<div className="dim" style={{ marginTop: 4 }}>
    {p.canonical && p.canonical !== p.input && <div>Real location: <span className="mono">{p.canonical}</span></div>}
    <div>{p.exists ? "Exists" : p.willCreate ? "Will be created on save" : "Does not exist"} · {p.kind === "git-repository" ? "a Git repository" : p.kind === "directory" ? "a folder for repositories" : p.kind}{p.exists ? ` · ${p.writable ? "writable" : "not writable"}` : ""}{p.freeBytes != null ? ` · ${(p.freeBytes / 1073741824).toFixed(1)} GB free` : ""}</div>
    {p.errors.map((e, i) => <div key={i} className="bad">✗ {e}</div>)}
    {p.warnings.map((w, i) => <div key={i}>⚠ {w}</div>)}
    {p.errors.length === 0 && <div className="ok">✓ passed the server's checks</div>}
  </div>);
}

type Step = { name: string; status: string; detail: string };
type Reg = { ok: boolean; outcome: string; steps: Step[]; clonePath?: string };

/** Registers a project from a source repository. The source is only read; a separate disposable clone becomes the project's repository. */
export function ProjectRegistration({ profiles }: { profiles: string[] }) {
  const { data: cfg } = useLoad(() => get("/settings/configuration"), []);
  const defaultRoot: string = cfg?.fields.workspaceDefaultRoot.effective ?? "";
  const [f, setF] = useState({ name: "", sourcePath: "", workspaceRoot: "", baseBranch: "", baselineCommit: "", verifyProfile: profiles[0] ?? "", writeRoots: "", useExistingClone: false });
  const [rep, setRep] = useState<Reg | null>(null);
  const [ok, setOk] = useState(false);
  const [err, setErr] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const set = (k: string, v: any) => { setF({ ...f, [k]: v }); setRep(null); };
  const req = (confirm: boolean) => ({ name: f.name, sourcePath: f.sourcePath.trim(), workspaceRoot: f.workspaceRoot.trim() || null, baseBranch: f.baseBranch.trim() || null,
    baselineCommit: f.baselineCommit.trim() || null, verifyProfile: f.verifyProfile, writeRoots: f.writeRoots.split(",").map((x) => x.trim()).filter(Boolean), useExistingClone: f.useExistingClone, confirm });
  const act = async (fn: () => Promise<void>) => { setBusy(true); setErr(null); try { await fn(); } catch (e) { setErr(e); if (e instanceof ApiError && e.data?.steps) setRep(e.data); } finally { setBusy(false); } };

  return (<>
    <h3>Register a project from a source repository</h3>
    <div className="card">
      <div className="dim">The source repository is a reference only. Autonomix reads it to make a separate disposable clone inside the workspace root, and registers the clone. The source is never registered, never writable by an agent, and never changed. An existing clone is never overwritten. Uncommitted changes in the source are not copied.</div>
      <div className="row gap"><label className="grow">Project name<br /><input style={{ width: "100%" }} placeholder="Project name (also the clone folder name)" value={f.name} onChange={(e) => set("name", e.target.value)} /></label>
        <label>Verification profile<br /><select value={f.verifyProfile} onChange={(e) => set("verifyProfile", e.target.value)}>{profiles.map((p) => <option key={p}>{p}</option>)}</select></label></div>
      <label>Source repository path<br /><input className="mono" style={{ width: "100%" }} placeholder="/absolute/path/to/the/source/repository" value={f.sourcePath} onChange={(e) => set("sourcePath", e.target.value)} /></label>
      <label>Workspace root<br /><input className="mono" style={{ width: "100%" }} placeholder={defaultRoot} value={f.workspaceRoot} onChange={(e) => set("workspaceRoot", e.target.value)} /></label>
      <div className="dim">Empty: the default workspace root in force now. It must be inside an allowed repository root that is already active (not one saved and awaiting restart).</div>
      <div className="row gap"><label>Base branch<br /><input placeholder="current branch" value={f.baseBranch} onChange={(e) => set("baseBranch", e.target.value)} /></label>
        <label className="grow">Baseline commit<br /><input className="mono" style={{ width: "100%" }} placeholder="empty: tip of the base branch" value={f.baselineCommit} onChange={(e) => set("baselineCommit", e.target.value)} /></label></div>
      <label>Default write roots to suggest for new work items (comma separated, relative to the repository)<br /><input className="mono" style={{ width: "100%" }} placeholder="src, tests" value={f.writeRoots} onChange={(e) => set("writeRoots", e.target.value)} /></label>
      <label className="row gap"><input type="checkbox" checked={f.useExistingClone} onChange={(e) => set("useExistingClone", e.target.checked)} /> Use the clone that already exists at that location, if it is isolated and at the baseline</label>
      <Err e={err} />
      {rep && <div className="gap">{rep.steps.map((s, i) => <div key={i} className={s.status === "fail" ? "bad" : s.status === "warn" ? "" : "ok"}>{s.status === "pass" ? "✓" : s.status === "warn" ? "⚠" : "✗"} <b>{s.name}</b> <span className="dim">{s.detail}</span></div>)}
        {rep.outcome === "registered-incomplete" && <div className="err">Registered, but not fully recorded; see the failed step.</div>}
        {rep.outcome === "registered" && <div className="banner" role="status">Registered. The project now uses the clone <span className="mono">{rep.clonePath}</span>; find it under Developer.</div>}</div>}
      <div className="row gap">
        <button className="btn ghost" disabled={busy || !f.sourcePath || !f.name.trim()} onClick={() => act(async () => { const r = await post("/settings/projects/prepare", req(false)); setRep(r); setOk(false); })}>Check</button>
        <label className="row"><input type="checkbox" checked={ok && rep?.outcome === "ready"} disabled={!(rep?.ok && rep.outcome === "ready")} onChange={(e) => setOk(e.target.checked)} /> I confirm: create the clone and register it</label>
        <button className="btn" disabled={busy || !(ok && rep?.outcome === "ready")} onClick={() => act(async () => { setRep(await post("/settings/projects/register", req(true))); setOk(false); })}>Create clone and register</button>
      </div>
    </div>
  </>);
}
