import { get } from "../api";
import { Pill, Err, useLoad, when } from "../ui";
import type { Live } from "../App";

export function Dashboard({ live, go }: { live: Live; go: (p: string) => void }) {
  const status = useLoad(() => get("/status"), [live.tick]);
  const tasks = useLoad(() => get("/tasks?take=8"), [live.tick]);
  const items = useLoad(() => get("/work-items"), [live.tick]);
  const s = status.data;
  return (
    <>
      <h2>Dashboard</h2>
      <Err e={status.error ?? tasks.error ?? items.error} />
      <div className="row cards">
        <div className="card grow"><b>Ollama (local)</b><div>{s?.ollama.reachable ? <span className="pill ok">reachable {s.ollama.version}</span> : <span className="pill bad">not reachable</span>}</div>
          <div className="dim">{s?.ollama.models.filter((m: any) => !m.remote).length ?? 0} local models{s?.ollama.models.some((m: any) => m.remote) ? " · cloud models are listed but blocked" : ""}</div></div>
        <div className="card grow"><b>Container runtime</b><div>{s?.docker.available ? <span className="pill ok">docker {s.docker.version}</span> : <span className="pill bad">unavailable</span>}</div>
          <div className="dim">run profiles: {s?.runProfiles.join(", ") || "none"}</div></div>
        <div className="card grow"><b>Evidence chain</b><div>{s ? (s.evidenceChain.ok ? <span className="pill ok">intact</span> : <span className="pill bad">broken at #{s.evidenceChain.firstBadId}</span>) : "…"}</div>
          <div className="dim">{s?.evidenceChain.records ?? 0} records · tamper-evident, not tamper-proof</div></div>
      </div>
      <h3>Work items</h3>
      {(items.data ?? []).slice(0, 6).map((w: any) => (
        <div className="card row" key={w.id}><span className="grow">{w.title}</span><Pill v={w.status} /><span className="dim">{when(w.createdAt)}</span></div>
      ))}
      {items.data?.length === 0 && <div className="dim">None yet. <a href="#" onClick={(e) => { e.preventDefault(); go("Developer"); }}>Create one in Developer.</a></div>}
      <h3>Recent tasks</h3>
      <table><tbody>{(tasks.data ?? []).map((t: any) => (
        <tr key={t.id}><td><Pill v={t.status} /></td><td>{t.kind}</td><td className="grow">{t.prompt.slice(0, 90).replace(/\n/g, " ")}</td><td className="dim">{t.iterations} turns · {t.toolCalls} tool calls</td><td className="dim">{when(t.createdAt)}</td></tr>
      ))}</tbody></table>
    </>
  );
}
