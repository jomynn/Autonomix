import { useEffect, useRef, useState } from "react";
import { get } from "../api";
import type { Live } from "../App";
import { Err, Pill, useStateChanges, when } from "../ui";
import { Skeleton, useNewIds } from "../motion";

const stateClass = (s: string) => (s === "Running" ? "warn" : s === "WaitingApproval" ? "bad" : s === "Queued" ? "info" : "ok");

export function Monitor({ live }: { live: Live }) {
  const [snap, setSnap] = useState<any>(null);
  const [err, setErr] = useState<unknown>(null);

  // Fallback poll every 5 s, plus a reload for each batch of state-changing events (streamed text is ignored).
  const [pulse, setPulse] = useState(0);
  useEffect(() => { const id = setInterval(() => setPulse((p) => p + 1), 5000); return () => clearInterval(id); }, []);
  const changes = useStateChanges(live, 1000);

  // Every response is accepted unless a newer request has already answered, so a slow /monitor still updates the page.
  const seq = useRef(0), shown = useRef(0);
  useEffect(() => {
    const n = ++seq.current;
    get("/monitor").then(
      (d) => { if (n > shown.current) { shown.current = n; setSnap(d); setErr(null); } },
      (e) => { if (n > shown.current) setErr(e); });
  }, [changes, pulse]);

  const agents: any[] = snap?.agents ?? [];
  const items: any[] = snap?.workItems ?? [];
  const fresh = useNewIds([...agents.map((a) => a.id), ...items.map((w) => w.id)], snap != null);
  return (
    <>
      <h2>Team monitor</h2>
      <Err e={err} />
      {!snap && !err && <Skeleton lines={4} />}
      {snap && (
        <div className="row">
          <span className="pill info">{agents.filter((a) => a.state === "Running").length} running</span>{" "}
          <span className="pill info">{snap.queue} queued</span>{" "}
          <span className={"pill " + (snap.pendingApprovals ? "bad" : "ok")}>{snap.pendingApprovals} waiting for approval</span>{" "}
          <span className="dim">updated {when(snap.at)}</span>
        </div>
      )}
      <h3>Agents</h3>
      {agents.length === 0 && snap && <div className="dim">No agents yet.</div>}
      {agents.map((a) => (
        <div className={"card" + (fresh.has(a.id) ? " m-new" : "")} key={a.id}>
          <b>{a.name}</b> <span className="dim">{a.role} · {a.provider} · {a.model}</span>{" "}
          <span className={"pill " + stateClass(a.state)}>{a.state}</span>
          {a.waitingApprovals > 0 && <> <span className="pill bad">{a.waitingApprovals} approval</span></>}
          {a.active && <div className="dim">{a.active.kind} task since {when(a.active.startedAt)} · {a.active.iterations} steps · {a.active.toolCalls} tool calls</div>}
          <div className="dim">24h: {a.done24h} done, {a.failed24h} failed{a.queued ? ` · ${a.queued} queued` : ""}{a.last ? ` · last ${a.last.status} ${when(a.last.finishedAt)}` : ""}</div>
        </div>
      ))}
      <h3>Work items</h3>
      {items.length === 0 && snap && <div className="dim">No recent work items.</div>}
      {items.map((w) => (
        <div className={"card" + (fresh.has(w.id) ? " m-new" : "")} key={w.id}>
          <b>{w.title}</b> <Pill v={w.status} /> <span className="dim">{w.team ? `team ${w.team} · ` : ""}developer {w.developer}</span>
          <div>
            <span className="dim">verify </span><Pill v={w.verification == null ? "—" : w.verification ? "pass" : "Failed"} />
            {w.chain.map((c: any, i: number) => (
              <span key={i}> → <span className="dim">{c.agent}</span> <Pill v={c.state === "done" ? c.verdict : c.state === "reviewing" ? "Reviewing" : "waiting"} /></span>
            ))}
            <span> → <span className="dim">Owner</span> <Pill v={w.status === "ReadyForOwner" ? "Pending" : "waiting"} /></span>
          </div>
          <div className="dim">updated {when(w.updatedAt)}</div>
        </div>
      ))}
    </>
  );
}
