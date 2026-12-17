import { useState } from "react";
import { get, post } from "../api";
import { Err, Pill, useAction, useLoad, when } from "../ui";
import type { Live } from "../App";
import { CheckDraw, Skeleton, useNewIds } from "../motion";

export function Approvals({ live }: { live: Live }) {
  const list = useLoad(() => get("/approvals"), [live.tick]);
  const act = useAction();
  // A decided card slides away (right when approved, left when rejected) before the list reloads without it.
  const [leaving, setLeaving] = useState<Record<string, "ok" | "bad">>({});
  const decide = (id: string, approve: boolean) => act.run(async () => {
    await post(`/approvals/${id}/decide`, { approve });
    setLeaving((l) => ({ ...l, [id]: approve ? "ok" : "bad" }));
    await new Promise((r) => setTimeout(r, window.matchMedia("(prefers-reduced-motion: reduce)").matches ? 0 : 260));
    await list.reload();
    setLeaving((l) => { const { [id]: _, ...rest } = l; return rest; });
  });
  const fresh = useNewIds((list.data ?? []).map((x: any) => x.id), list.data != null);
  const pending = (list.data ?? []).filter((a: any) => a.status === "Pending");
  const rest = (list.data ?? []).filter((a: any) => a.status !== "Pending");
  return (
    <>
      <h2>Approvals</h2>
      <Err e={act.error ?? list.error} />
      <div className="dim">An approval covers exactly the action shown below, once. If the agent asks for anything different, it asks again.</div>
      {!list.data && !list.error && <Skeleton lines={3} />}
      {list.data && pending.length === 0 && <div className="card dim clear"><CheckDraw /> Nothing is waiting.</div>}
      {pending.map((a: any) => (
        <div className={"card" + (fresh.has(a.id) ? " m-new" : "") + (leaving[a.id] ? " m-leave-" + leaving[a.id] : "")} key={a.id}>
          <div className="row"><b>{a.tool}</b><Pill v={a.status} /><span className="dim">expires {when(a.expiresAt)}</span></div>
          <pre>{pretty(a.argsJson)}</pre>
          <div className="row"><button className="btn ok" disabled={act.busy} onClick={() => decide(a.id, true)}>Approve this action</button>
            <button className="btn bad" disabled={act.busy} onClick={() => decide(a.id, false)}>Reject</button>
            <span className="dim mono">hash {a.argsHash.slice(0, 16)}…</span></div>
        </div>
      ))}
      <h3>History</h3>
      <table><tbody>{rest.map((a: any) => (
        <tr key={a.id} className={fresh.has(a.id) ? "m-new" : undefined}><td><Pill v={a.status} /></td><td>{a.tool}</td><td className="mono">{a.argsJson.slice(0, 80)}</td><td className="dim">{a.decidedBy ?? ""}</td><td className="dim">{when(a.decidedAt ?? a.createdAt)}</td></tr>
      ))}</tbody></table>
    </>
  );
}

const pretty = (j: string) => { try { return JSON.stringify(JSON.parse(j), null, 2); } catch { return j; } };
