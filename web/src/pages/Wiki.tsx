import { useState } from "react";
import { ApiError, del, get, post, put } from "../api";
import { Err, useAction, useLoad, when } from "../ui";

type Agent = { id: string; name: string; role: string; grants: { tools: string[] } };
type PageMeta = { id: string; path: string; title: string; summary: string; chars: number; version: number; sha: string; updatedBy: string; updatedAt: string };
type Index = { usedChars: number; maxChars: number; maxPages: number; maxPageChars: number; pages: PageMeta[] };
type Revision = { version: number; title: string; updatedBy: string; updatedAt: string; chars: number; sha: string };
type Full = { page: PageMeta; content: string; revisions: Revision[] };
type Draft = { path: string; title: string; summary: string; content: string; baseVersion: number | null };

const blank: Draft = { path: "", title: "", summary: "", content: "", baseVersion: null };
const by = (s: string) => (s === "owner" ? "you" : s.startsWith("task:") ? "agent (task " + s.slice(5, 13) + ")" : s);

export function Wiki() {
  const agents = useLoad<Agent[]>(() => get("/agents"), []);
  const [agentId, setAgentId] = useState("");
  const current = agentId || agents.data?.[0]?.id || "";
  const idx = useLoad<Index | null>(() => (current ? get(`/agents/${current}/wiki`) : Promise.resolve(null)), [current]);
  const [open, setOpen] = useState<Full | null>(null);
  const [old, setOld] = useState<{ version: number; content: string } | null>(null);
  const [draft, setDraft] = useState<Draft | null>(null);
  const act = useAction();

  const off = idx.error instanceof ApiError && idx.error.status === 400 && /turned off/i.test(idx.error.message);
  const agent = agents.data?.find((a) => a.id === current);
  const holds = agent?.grants.tools.filter((t) => t.startsWith("wiki_")) ?? [];

  const show = (id: string) => act.run(async () => { setDraft(null); setOld(null); setOpen(await get<Full>(`/wiki/pages/${id}`)); });
  const save = () => act.run(async () => {
    const r = await put<{ page: PageMeta }>(`/agents/${current}/wiki`, draft);
    setDraft(null); await idx.reload(); await show(r.page.id);
  });
  const remove = (p: PageMeta) => {
    if (!confirm(`Delete page "${p.path}" and its earlier versions? The agent loses this note.`)) return;
    void act.run(async () => { await del(`/wiki/pages/${p.id}`); setOpen(null); idx.reload(); });
  };
  const viewOld = (v: number) => act.run(async () => { const r = await get<{ content: string }>(`/wiki/pages/${open!.page.id}/revisions/${v}`); setOld({ version: v, content: r.content }); });
  const restore = (v: number) => act.run(async () => { await post(`/wiki/pages/${open!.page.id}/restore`, { version: v }); setOld(null); await idx.reload(); await show(open!.page.id); });

  const pct = idx.data ? Math.min(100, (idx.data.usedChars / idx.data.maxChars) * 100) : 0;

  return (
    <>
      <h2>Agent wiki</h2>
      <div className="banner">
        Long-term memory. Each agent keeps its own small wiki of markdown pages between tasks: it sees an index of page titles in its instructions,
        reads pages with <code>wiki_read</code> and saves notes with <code>wiki_write</code>. An agent can only reach its own pages, the whole wiki has a
        size budget, values that look like secrets are removed, and every change is logged with the earlier version kept so you can put it back.
      </div>

      {off ? (
        <div className="card">
          <b>The agent wiki is turned off.</b>
          <p className="dim">Only you can turn it on, in configuration. Set this in <code>appsettings.json</code> and restart:</p>
          <pre>{`{ "Autonomix": { "Wiki": { "Enabled": true, "MaxTotalChars": 400000 } } }`}</pre>
          <p className="dim">or start with <code>Autonomix__Wiki__Enabled=true</code>. Then grant <code>wiki_read</code>, <code>wiki_search</code> and <code>wiki_write</code> on the Agents page. See <code>docs/13-AGENT-WIKI.md</code>.</p>
        </div>
      ) : (
        <>
          <Err e={agents.error ?? idx.error ?? act.error} />
          <div className="row">
            <label>Agent{" "}
              <select value={current} onChange={(e) => { setAgentId(e.target.value); setOpen(null); setDraft(null); }}>
                {(agents.data ?? []).map((a) => <option key={a.id} value={a.id}>{a.name} ({a.role})</option>)}
              </select>
            </label>
            <span className="dim">{holds.length ? "holds " + holds.join(", ") : "holds no wiki tool: it will not see or change this wiki"}</span>
            <span className="grow" />
            <button className="btn" disabled={!current || act.busy} onClick={() => { setOpen(null); setDraft({ ...blank }); }}>New page</button>
          </div>

          {idx.data && (
            <div className="card gap">
              <div className="row">
                <b>{idx.data.pages.length}</b><span className="dim">of {idx.data.maxPages} pages ·</span>
                <b>{idx.data.usedChars.toLocaleString()}</b><span className="dim">of {idx.data.maxChars.toLocaleString()} characters</span>
              </div>
              <div className="meter gap" title={`${pct.toFixed(1)}% of the budget`} style={{ height: 8, borderRadius: 4, background: "var(--line, #8883)" }}>
                <div style={{ width: `${pct}%`, height: "100%", borderRadius: 4, background: pct > 90 ? "var(--bad, #c44)" : pct > 70 ? "var(--warn, #c90)" : "var(--ok, #4a6)" }} />
              </div>
              {idx.data.pages.length === 0 ? <p className="dim">No pages yet.</p> : (
                <table className="gap">
                  <thead><tr><th>Page</th><th>Title and summary</th><th>Size</th><th>Version</th><th>Last change</th></tr></thead>
                  <tbody>
                    {idx.data.pages.map((p) => (
                      <tr key={p.id} onClick={() => show(p.id)} style={{ cursor: "pointer" }} className={open?.page.id === p.id ? "on" : undefined}>
                        <td className="mono">{p.path}</td>
                        <td><b>{p.title}</b>{p.summary && <span className="dim"> — {p.summary}</span>}</td>
                        <td className="dim">{p.chars.toLocaleString()}</td>
                        <td className="dim">v{p.version}</td>
                        <td className="dim">{by(p.updatedBy)} · {when(p.updatedAt)}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              )}
            </div>
          )}

          {open && !draft && (
            <div className="card gap">
              <div className="row">
                <b>{open.page.title}</b><span className="mono dim">{open.page.path} · v{open.page.version}</span>
                <span className="grow" />
                <button className="btn" disabled={act.busy} onClick={() => setDraft({ path: open.page.path, title: open.page.title, summary: open.page.summary, content: open.content, baseVersion: open.page.version })}>Edit</button>{" "}
                <button className="btn ghost" disabled={act.busy} onClick={() => remove(open.page)}>Delete</button>{" "}
                <button className="btn ghost" onClick={() => { setOpen(null); setOld(null); }}>Close</button>
              </div>
              {open.page.summary && <div className="dim">{open.page.summary}</div>}
              <pre style={{ whiteSpace: "pre-wrap" }}>{open.content || "(empty)"}</pre>
              {open.revisions.length > 0 && (
                <details>
                  <summary className="dim">{open.revisions.length} earlier version{open.revisions.length === 1 ? "" : "s"}</summary>
                  <table className="gap">
                    <thead><tr><th>Version</th><th>Title</th><th>Size</th><th>By</th><th></th></tr></thead>
                    <tbody>
                      {open.revisions.map((r) => (
                        <tr key={r.version}>
                          <td>v{r.version}</td><td>{r.title}</td><td className="dim">{r.chars.toLocaleString()}</td><td className="dim">{by(r.updatedBy)} · {when(r.updatedAt)}</td>
                          <td><button className="btn ghost" disabled={act.busy} onClick={() => viewOld(r.version)}>View</button>{" "}
                            <button className="btn ghost" disabled={act.busy} onClick={() => restore(r.version)}>Restore</button></td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                  {old && <><div className="dim gap">Version {old.version}:</div><pre style={{ whiteSpace: "pre-wrap" }}>{old.content || "(empty)"}</pre></>}
                </details>
              )}
            </div>
          )}

          {draft && (
            <div className="card gap">
              <b>{draft.baseVersion ? `Edit ${draft.path} (replacing v${draft.baseVersion})` : "New page"}</b>
              <div className="row gap">
                <input className="mono" style={{ width: 240 }} placeholder="path, e.g. projects/autonomix" disabled={!!draft.baseVersion} value={draft.path} onChange={(e) => setDraft({ ...draft, path: e.target.value })} />
                <input className="grow" placeholder="title (one line)" value={draft.title} onChange={(e) => setDraft({ ...draft, title: e.target.value })} />
              </div>
              <input className="wide gap" placeholder="summary: one line shown in the agent's index" value={draft.summary} onChange={(e) => setDraft({ ...draft, summary: e.target.value })} />
              <textarea className="wide mono gap" rows={14} placeholder="markdown" value={draft.content} onChange={(e) => setDraft({ ...draft, content: e.target.value })} />
              <div className="dim">{draft.content.length.toLocaleString()} of {idx.data?.maxPageChars.toLocaleString()} characters for one page. Do not put keys or passwords here.</div>
              <div className="gap">
                <button className="btn" disabled={act.busy || !draft.path.trim() || !draft.title.trim()} onClick={save}>Save</button>{" "}
                <button className="btn ghost" onClick={() => setDraft(null)}>Cancel</button>
              </div>
            </div>
          )}
        </>
      )}
    </>
  );
}
