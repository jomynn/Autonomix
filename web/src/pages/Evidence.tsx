import { useState } from "react";
import { setQuery, type Route } from "../router";
import { get } from "../api";
import { Err, useLoad, when } from "../ui";
import type { Live } from "../App";
import { Skeleton, useNewIds } from "../motion";

export function Evidence({ live, route }: { live: Live; route: Route }) {
  // The address holds the filter: /evidence?task=<taskId>.
  const taskId = route.query.get("task") ?? "";
  const setTaskId = (v: string) => setQuery({ task: v });
  const [open, setOpen] = useState<number | null>(null);
  const list = useLoad(() => get(`/evidence?take=200${taskId ? "&taskId=" + encodeURIComponent(taskId) : ""}`), [taskId, live.tick]);
  const chain = useLoad(() => get("/evidence/verify"), [live.tick]);
  const fresh = useNewIds((list.data ?? []).map((x: any) => x.id), list.data != null);
  return (
    <>
      <h2>Evidence</h2>
      <Err e={list.error ?? chain.error} />
      <div className="card row">
        <span>Chain: {chain.data ? (chain.data.ok ? <span className="pill ok">intact · {chain.data.records} records</span> : <span className="pill bad">{chain.data.reason}</span>) : "…"}</span>
        <span className="grow" />
        <input placeholder="filter by task id" value={taskId} onChange={(e) => setTaskId(e.target.value.trim())} className="mono" />
      </div>
      <div className="dim">Claimed = an agent said it. Observed = the platform saw it. Executed = the platform ran it. Verified = the platform checked it. Records are hash-chained: edits are detectable, not impossible.</div>
      {!list.data && !list.error && <Skeleton lines={5} />}
      <table><tbody>{(list.data ?? []).map((e: any) => (
        <tr key={e.id} className={fresh.has(e.id) ? "m-new" : undefined} onClick={() => setOpen(open === e.id ? null : e.id)} style={{ cursor: "pointer" }}>
          <td className="dim">#{e.id}</td><td className={"kind-" + e.kind}>{e.kind}</td><td>{e.type}</td><td className="dim">{when(e.at)}</td>
          <td className="mono grow">{open === e.id ? <pre>{pretty(e.dataJson)}</pre> : e.dataJson.slice(0, 90)}</td>
        </tr>
      ))}</tbody></table>
    </>
  );
}
const pretty = (j: string) => { try { return JSON.stringify(JSON.parse(j), null, 2); } catch { return j; } };
