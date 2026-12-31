import { useState } from "react";
import { Skeleton } from "../motion";
import { get } from "../api";
import { Err, useLoad, when } from "../ui";
import { chainNote, type ChainReply } from "../chainNote";
import { exportBundle, saveJson } from "../saveFile";
import { ANCHOR, LEVEL, ancestors, failedText, modelText, progressText, type Tree } from "./model";
import { CompletionText, Leave, Marks, NodeLink, StatusPill } from "./parts";
import type { EvidencePage, Impact, MapNode, MapView, NodeDetail } from "./types";

export const TABS = ["overview", "impact", "work", "evidence"] as const;
export type Tab = (typeof TABS)[number];
const TAB_NAMES: Record<Tab, string> = { overview: "Overview", impact: "Impact", work: "Work and agents", evidence: "Evidence" };

type Props = { view: MapView; tree: Tree; node: MapNode; tab: Tab; setTab: (t: Tab) => void; to: (id: string) => string };

export function Detail({ view, tree, node, tab, setTab, to }: Props) {
  const path = ancestors(tree, node.id).reverse();
  // The panel reloads with every answer of the map. Not every change adds a record, so the evidence id would miss some.
  const version = view.asOf.serverTime;
  return (
    <section className="card map-detail" aria-label={"Details of " + node.name}>
      <div className="dim">
        {view.project.name}{path.map((p) => <span key={p.id}> › <NodeLink node={p} to={to} /></span>)}
      </div>
      <h3><span className="dim">{LEVEL[node.type]}</span> {node.name}</h3>
      <Marks node={node} />
      <ExportButton key={node.id} node={node} />
      <div className="map-tabs" role="tablist">
        {TABS.map((t) => <button key={t} role="tab" aria-selected={t === tab} className={"chip" + (t === tab ? " on" : "")} onClick={() => setTab(t)}>{TAB_NAMES[t]}</button>)}
      </div>
      <div role="tabpanel">
        {tab === "overview" && <Overview key={node.id} tree={tree} node={node} version={version} to={to} />}
        {tab === "impact" && <ImpactTab key={node.id} tree={tree} node={node} version={version} to={to} />}
        {tab === "work" && <Work key={node.id} node={node} version={version} />}
        {tab === "evidence" && <Evidence key={node.id} tree={tree} node={node} version={version} recorded={view.asOf.lastEvidenceId} to={to} />}
      </div>
    </section>
  );
}

/** Says what the file holds, then reads the node's audit bundle and saves it. Nothing is changed or recorded on the server. */
function ExportButton({ node }: { node: MapNode }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [saved, setSaved] = useState("");
  const run = async () => {
    setBusy(true); setError(null); setSaved("");
    try {
      setSaved(await exportBundle(node, { ask: (t) => confirm(t), read: () => get(`/nodes/${node.id}/export`), save: saveJson }) ?? "");
    } catch (e) { setError(e); } finally { setBusy(false); }
  };
  return (
    <div>
      <button className="btn" disabled={busy} onClick={run}
        title="One file with this node's evidence, results and checkpoint, and everything under it. It also holds the records other work made in the same period.">
        {busy ? "Exporting…" : "Export for audit"}</button>
      {saved && <span className="dim"> Saved {saved}. Check it with --verify-bundle.</span>}
      <Err e={error} />
    </div>
  );
}

type TabProps = { tree: Tree; node: MapNode; version: string; to: (id: string) => string };

function Overview({ tree, node, version, to }: TabProps) {
  const detail = useLoad<NodeDetail>(() => get(`/nodes/${node.id}?take=1`), [node.id, version]);
  return (
    <>
      <Err e={detail.error} />
      {detail.data?.node.description && <p className="map-text">{detail.data.node.description}</p>}
      {node.problems.length > 0 && <div className="err">Stored data for this node cannot be fully read: {node.problems.join("; ")}. It is treated as not done.</div>}
      <dl className="map-facts">
        {node.reason && node.type === "Task" && <><dt>Cannot start because</dt><dd>{node.reason}</dd></>}
        {node.canStart && <><dt>Start</dt><dd>The graph allows work on this task.</dd></>}
        <dt>Completion</dt>
        <dd>{node.type === "Task" ? <CompletionText record={node.completion} state={node.completionState} />
          : node.completionState ? <CompletionText state={node.completionState} /> : <span className="dim">Not done.</span>}</dd>
        {node.status === "Done" && !node.unlockEligible && <><dt>Unlocking</dt><dd>Done but not verified: what depends on it stays locked.</dd></>}
        {node.taskCounts && <><dt>Tasks</dt><dd>{progressText(node.taskCounts)} · {failedText(node.taskCounts) ?? "0 failed"}</dd></>}
        {node.waitingOn.length > 0 && <><dt>Waiting on</dt><dd>{node.waitingOn.map((w) => (
          <div key={w.id}>{tree.byId.get(w.id) ? <NodeLink node={tree.byId.get(w.id)!} to={to} /> : w.name} <StatusPill status={w.status} />
            {w.status === "Done" && " done without verification"}</div>))}</dd></>}
      </dl>
      <h4>Blockers here and above</h4>
      {!detail.data ? <Skeleton lines={3} /> : detail.data.blockers.length === 0 ? <p className="dim">None.</p> : (
        <ul className="map-list">{detail.data.blockers.map((b) => (
          <li key={b.id}>
            <span className={"pill " + (b.status === "Open" ? "bad" : "ok")}>{b.status}</span> <strong>{b.category}</strong> ({b.severity}) on {b.nodeName}
            <div className="map-text">{b.description}</div>
            <div className="dim">Resolved when: {b.resolutionCriteria}</div>
            {b.resolutionNote && <div className="dim">Resolution, {when(b.resolvedAt)}: {b.resolutionNote}</div>}
            {b.evidenceIds.length > 0 && <div className="dim">Attached records: {b.evidenceIds.map((i) => "#" + i).join(", ")}</div>}
          </li>))}</ul>
      )}
    </>
  );
}

function ImpactTab({ tree, node, version, to }: TabProps) {
  const impact = useLoad<Impact>(() => get(`/nodes/${node.id}/impact`), [node.id, version]);
  const list = (title: string, ids: string[], empty: string) => (
    <>
      <h4>{title} ({ids.length})</h4>
      {ids.length === 0 ? <p className="dim">{empty}</p> : <ul className="map-list">{ids.map((id) => {
        const n = tree.byId.get(id);
        return <li key={id}>{n ? <><NodeLink node={n} to={to} /> <StatusPill status={n.status} /></> : id}</li>;
      })}</ul>}
    </>
  );
  if (impact.error) return <Err e={impact.error} />;
  if (!impact.data) return <Skeleton lines={3} />;
  return (
    <>
      <p className="dim">What would be held up if this node were blocked, and what finishing it would open. Nothing is changed by looking.</p>
      {list("This node and its unfinished work", impact.data.direct, "Nothing.")}
      {list("Held up elsewhere through dependencies", impact.data.downstream, "Nothing depends on it.")}
      {list("Parents that could not be finished", impact.data.cannotFinish, "None.")}
      {list("Tasks that would unlock if it were completed with verification", impact.data.wouldUnlock, "None.")}
    </>
  );
}

function Work({ node, version }: { node: MapNode; version: string }) {
  const [older, setOlder] = useState<string[]>([]);
  const before = older.at(-1);
  const detail = useLoad<NodeDetail>(() => get(`/nodes/${node.id}${before ? "?before=" + encodeURIComponent(before) : ""}`), [node.id, version, before]);
  if (node.type !== "Task") return <p className="dim">Work items belong to tasks. Open a task under this node to see its work and agents.</p>;
  if (detail.error) return <Err e={detail.error} />;
  if (!detail.data) return <Skeleton lines={3} />;
  return (
    <>
      {detail.data.unreadableWorkItems.map((id) => (
        <div key={id} className="err">Work item {id} is linked to this task, but its stored data cannot be read, so it is not listed. Its records are still on the Evidence tab.</div>))}
      {detail.data.workItems.length + detail.data.unreadableWorkItems.length === 0 && <p className="dim">No work item has been linked to this task.</p>}
      {detail.data.workItems.map((w) => (
        <article key={w.id} className="map-work">
          <h4>{w.title} <span className="pill info">{w.status}</span></h4>
          <dl className="map-facts">
            <dt>Owner decision</dt><dd>{w.decision ?? "none"}</dd>
            <dt>Platform tests</dt><dd>{w.testsPassed == null ? "not run" : w.testsPassed ? "passed" : "did not pass"}</dd>
            <dt>Completion</dt><dd><CompletionText record={w.completion} /></dd>
          </dl>
          <Leave page="Developer" sub={[w.id]} writes>Open work item</Leave>
          {w.agentTasks.length > 0 && (
            <table><thead><tr><th>Agent</th><th>Model</th><th>Run</th><th>State</th><th>Started</th><th>Records</th></tr></thead>
              <tbody>{w.agentTasks.map((t) => (
                <tr key={t.id}><td>{t.agentName}</td><td>{modelText(t)}</td><td>{t.kind}</td><td>{t.status}</td><td className="dim">{when(t.createdAt)}</td>
                  <td><Leave page="Evidence" query={{ task: t.id }}>Evidence</Leave></td></tr>))}</tbody></table>
          )}
        </article>
      ))}
      <div className="row">
        {older.length > 0 && <button className="btn" onClick={() => setOlder(older.slice(0, -1))}>Newer work items</button>}
        {detail.data.next && <button className="btn" onClick={() => setOlder([...older, detail.data!.next!])}>Older work items</button>}
      </div>
    </>
  );
}

function Evidence({ tree, node, version, recorded, to }: TabProps & { recorded: number }) {
  const [children, setChildren] = useState(node.type !== "Task");
  const [older, setOlder] = useState<number[]>([]);
  const before = older.at(-1);
  const page = useLoad<EvidencePage>(() => get(`/nodes/${node.id}/evidence?includeChildren=${children}&take=50${before ? "&before=" + before : ""}`), [node.id, version, children, before]);
  const chain = useLoad<ChainReply>(() => get("/evidence/verify"), [recorded]);
  const broken = chain.data && !chain.data.ok;
  const note = chain.data ? chainNote(chain.data) : null;
  return (
    <>
      <Err e={page.error ?? chain.error} />
      {broken && <div className="err">The evidence check failed: {note!.text}. Do not rely on any record below as unaltered.</div>}
      {note?.level === "note" && <div className="dim">{note.text}</div>}
      <p className="dim">
        Chain: {chain.data ? (chain.data.ok ? `intact over ${chain.data.records} records when last checked` : "failed") : "checking…"}. Records are tied to this node only by
        ids and stored links, never by time or name. The chain makes edits detectable, not impossible. Work done before a work item was linked may not appear.
        A record saying <em>Claimed</em> is only what an agent said.
      </p>
      {node.type !== "Task" && <label><input type="checkbox" checked={children} onChange={(e) => { setChildren(e.target.checked); setOlder([]); }} /> include everything under this node</label>}
      {page.data?.unresolved.map((u) => (
        <div key={u.reason + u.subjectId} className="err">
          {u.reason === "missing" ? `Record #${u.subjectId} is attached to a blocker but does not exist.` : `Record #${u.subjectId} and the database name different nodes; it is not attributed to either.`}
        </div>))}
      {!page.data ? <Skeleton lines={3} /> : page.data.records.length === 0 ? <p className="dim">No records are tied to this node.</p> : (
        <table><thead><tr><th>Record</th><th>Kind</th><th>Type</th><th>When</th><th>Node</th><th>How it is tied</th></tr></thead>
          <tbody>{page.data.records.map((r) => (
            <tr key={r.id}>
              <td className="dim" title={"hash " + r.hash}>#{r.id}</td><td className={"kind-" + r.kind}>{r.kind}</td><td>{r.type}</td><td className="dim">{when(r.at)}</td>
              <td>{tree.byId.get(r.nodeId) ? <NodeLink node={tree.byId.get(r.nodeId)!} to={to} /> : r.nodeId}</td>
              <td title={ANCHOR[r.anchor]}>{r.via} · {broken && r.anchor === "Chain" ? "chain check failed" : r.anchor}
                {r.taskId && <div><Leave page="Evidence" query={{ task: r.taskId }}>Run's records</Leave></div>}</td>
            </tr>))}</tbody></table>
      )}
      <ul className="dim map-legend">{Object.entries(ANCHOR).map(([k, v]) => <li key={k}><strong>{k}</strong>: {v}.</li>)}</ul>
      <div className="row">
        {older.length > 0 && <button className="btn" onClick={() => setOlder(older.slice(0, -1))}>Newer records</button>}
        {page.data?.next && <button className="btn" onClick={() => setOlder([...older, page.data!.next!])}>Older records</button>}
      </div>
    </>
  );
}
