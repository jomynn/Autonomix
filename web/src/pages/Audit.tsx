import { get } from "../api";
import type { Live } from "../App";
import { NOT_RECORDED, modelOf, resultText, whoText } from "../auditText";
import { Skeleton } from "../motion";
import { href, linkClick, setQuery, type Route } from "../router";
import { Err, useLoad, when } from "../ui";

type Check = { name: string; status: string; summary: string; details: string[] };
type Row = {
  workItemId: string; title: string; projectName: string; nodeId: string | null; diffSha: string | null; passed: boolean | null; model: string | null; provider: string | null;
  requestedBy: string | null; at: string | null; ownerDecision: string | null; unreadable: boolean; checks: Check[];
};
type Run = { evidenceId: number; at: string; passed: boolean; diffSha: string | null; model: string | null; provider: string | null; requestedBy: string | null; hash: string };
const PAGE = 50;

/** The local audits, read only: running one is on the Developer page, and accepting stays there with the Owner. */
export function Audit({ live, route }: { live: Live; route: Route }) {
  const id = route.sub[0];
  return id ? <One key={id} id={id} live={live} /> : <List live={live} route={route} />;
}

function Result({ audit }: { audit: { passed: boolean | null; unreadable: boolean } }) {
  const r = resultText(audit);
  return <span className={"pill " + r.tone}>{r.text}</span>;
}

function List({ live, route }: { live: Live; route: Route }) {
  const skip = Math.max(0, Number(route.query.get("from")) || 0);
  const list = useLoad<{ total: number; audits: Row[] }>(() => get(`/audits?take=${PAGE}&skip=${skip}`), [skip, live.tick]);
  const d = list.data;
  return (
    <>
      <h2>Audit</h2>
      <div className="dim">The newest local audit of each work item. A passed audit is one condition for accepting, not an approval, and the model's part of it is a claim that can only block.
        To let someone else read this, make an access token with the <code>audit:read</code> scope on the Access page.</div>
      <Err e={list.error} />
      {!d && !list.error && <Skeleton lines={5} />}
      {d && d.audits.length === 0 && <div className="dim">{skip > 0 ? "No more audits." : "No work item has been audited yet."}</div>}
      {d && d.audits.length > 0 && (
        <table>
          <thead><tr><th>Work item</th><th>Project</th><th>Result</th><th>Requested by</th><th>Model</th><th>When</th><th>Owner decision</th></tr></thead>
          <tbody>{d.audits.map((a) => {
            const to = href("Audit", [a.workItemId]);
            return (
              <tr key={a.workItemId}>
                <td><a href={to} onClick={linkClick(to)}>{a.title}</a></td><td>{a.projectName}</td><td><Result audit={a} /></td>
                <td>{whoText(a.requestedBy)}</td><td>{modelOf(a)}</td><td className="dim">{a.at ? when(a.at) : NOT_RECORDED}</td><td>{a.ownerDecision ?? "none"}</td>
              </tr>);
          })}</tbody>
        </table>
      )}
      {d && (skip > 0 || skip + d.audits.length < d.total) && (
        <div className="row gap">
          <button className="btn ghost" disabled={skip === 0} onClick={() => setQuery({ from: skip > PAGE ? String(skip - PAGE) : null })}>Newer</button>
          <span className="dim">{skip + 1} to {skip + d.audits.length} of {d.total}</span>
          <button className="btn ghost" disabled={skip + d.audits.length >= d.total} onClick={() => setQuery({ from: String(skip + PAGE) })}>Older</button>
        </div>
      )}
    </>
  );
}

function One({ id, live }: { id: string; live: Live }) {
  const audit = useLoad<Row & { history: Run[] }>(() => get("/audits/" + encodeURIComponent(id)), [id, live.tick]);
  const a = audit.data;
  const back = href("Audit"), item = href("Developer", [id]);
  return (
    <>
      <div className="dim"><a href={back} onClick={linkClick(back)}>Audit</a> ›</div>
      <h2>{a?.title ?? "Audit"}</h2>
      <Err e={audit.error} />
      {!a && !audit.error && <Skeleton lines={5} />}
      {a && (
        <>
          <dl className="map-facts">
            <dt>Result</dt><dd><Result audit={a} /></dd>
            <dt>Requested by</dt><dd>{whoText(a.requestedBy)}</dd>
            <dt>Model</dt><dd>{modelOf(a)}</dd>
            <dt>When</dt><dd>{a.at ? when(a.at) : NOT_RECORDED}</dd>
            <dt>Diff hash</dt><dd className="mono">{a.diffSha ?? NOT_RECORDED}</dd>
            <dt>Owner decision</dt><dd>{a.ownerDecision ?? "none"}</dd>
          </dl>
          <div className="gap"><a className="btn ghost" href={item} onClick={linkClick(item)}>Open work item</a></div>
          <h3>Checks</h3>
          <table><thead><tr><th>Check</th><th>Status</th><th>Summary</th></tr></thead>
            <tbody>{a.checks.map((c) => (
              <tr key={c.name}><td>{c.name}</td><td><span className={"pill " + (c.status === "pass" ? "ok" : c.status === "warn" ? "info" : "bad")}>{c.status}</span></td>
                <td>{c.summary}{c.details.length > 0 && <ul className="dim">{c.details.map((x, i) => <li key={i} className="mono">{x}</li>)}</ul>}</td></tr>))}</tbody></table>
          <h3>Every audit of this work item</h3>
          {a.history.length === 0 ? <div className="dim">No evidence record of an audit was found.</div> : (
            <table><thead><tr><th>Record</th><th>Result</th><th>Requested by</th><th>Model</th><th>When</th><th>Diff hash</th></tr></thead>
              <tbody>{a.history.map((h) => (
                <tr key={h.evidenceId}><td className="dim" title={"hash " + h.hash}>#{h.evidenceId}</td><td><Result audit={{ passed: h.passed, unreadable: false }} /></td>
                  <td>{whoText(h.requestedBy)}</td><td>{modelOf(h)}</td><td className="dim">{when(h.at)}</td><td className="mono dim">{h.diffSha?.slice(0, 12) ?? NOT_RECORDED}</td></tr>))}</tbody></table>
          )}
        </>
      )}
    </>
  );
}
