import { useEffect, useState } from "react";
import { get } from "../api";
import { Err, Pill, useLoad, useStateChanges, when } from "../ui";
import type { Live } from "../App";

/* Colour roles (validated with the dataviz script against the panel surface): stage identity uses three categorical slots,
   success/failure uses the blue slot and the fixed critical status colour. Text never wears a series colour. */
const STAGE_COLOUR: Record<string, string> = { develop: "var(--s1)", verify: "var(--s2)", review: "var(--s3)" };
const STAGE_NAME: Record<string, string> = { develop: "Develop", verify: "Verify (platform)", review: "Review" };

const dur = (s: number | null | undefined) => {
  if (s == null) return "—";
  if (s < 90) return `${Math.round(s)}s`;
  if (s < 5400) return `${Math.floor(s / 60)}m ${Math.round(s % 60)}s`;
  return `${Math.floor(s / 3600)}h ${Math.round((s % 3600) / 60)}m`;
};
const pct = (v: number | null | undefined) => (v == null ? "—" : `${Math.round(v * 100)}%`);
const niceMax = (v: number) => { if (v <= 0) return 1; const p = 10 ** Math.floor(Math.log10(v)); const n = v / p; return (n <= 1 ? 1 : n <= 2 ? 2 : n <= 5 ? 5 : 10) * p; };

type Tip = { x: number; y: number; value: string; label: string } | null;
function useTip() {
  const [tip, setTip] = useState<Tip>(null);
  const on = (value: string, label: string) => ({
    onPointerMove: (e: React.PointerEvent) => setTip({ x: e.clientX, y: e.clientY, value, label }),
    onPointerLeave: () => setTip(null), onBlur: () => setTip(null),
    onFocus: (e: React.FocusEvent) => { const r = (e.currentTarget as Element).getBoundingClientRect(); setTip({ x: r.left + r.width / 2, y: r.top, value, label }); },
  });
  const node = tip && <div className="tip" style={{ left: tip.x + 12, top: tip.y + 12 }}><div className="tip-v">{tip.value}</div><div className="tip-l">{tip.label}</div></div>;
  return { on, node };
}

function Kpi({ icon, label, value, chip }: { icon: string; label: string; value: string; chip?: { t: string; c: "ok" | "warn" | "plain" } }) {
  return <div className="kpi"><span className="kpi-ico" aria-hidden>{icon}</span><div><div className="dim">{label}</div><div className="kpi-v">{value}</div></div>{chip && <span className={"kchip " + chip.c}>{chip.t}</span>}</div>;
}

function Stat({ label, value, note, hero }: { label: string; value: string; note?: string; hero?: boolean }) {
  return <div className={"stat" + (hero ? " hero" : "")}><div className="stat-l">{label}</div><div className="stat-v">{value}</div>{note && <div className="stat-n">{note}</div>}</div>;
}

const SEV: Record<string, { icon: string; word: string }> = { critical: { icon: "✖", word: "Critical" }, warning: { icon: "▲", word: "Warning" }, info: { icon: "●", word: "Info" } };

function Alerts({ alerts, go }: { alerts: any[]; go: (p: string) => void }) {
  // Info notes (known limits, advice) do not need action, so they never hide the all-clear state.
  const clear = alerts.every((a) => a.severity === "info");
  return (<>
    {clear && <div className="card alert-ok">● All clear: the model provider and the evidence chain are healthy, nothing is waiting for you.</div>}
    {alerts.length > 0 && <div className="card" style={{ padding: 0 }}>
      {alerts.map((a) => (
        <div className={"alert " + a.severity} key={a.id}>
          <span className="alert-sev">{SEV[a.severity].icon} {SEV[a.severity].word}</span>
          <div className="grow"><b>{a.title}</b><div className="dim">{a.detail}</div></div>
          <button className="btn ghost" onClick={() => go(a.page)}>Open {a.page}</button>
        </div>
      ))}
    </div>}
  </>);
}

function DailyChart({ daily }: { daily: any[] }) {
  const { on, node } = useTip();
  const [table, setTable] = useState(false);
  const W = 640, H = 190, L = 34, B = 24, T = 8, R = 8;
  const max = niceMax(Math.max(1, ...daily.map((d) => d.succeeded + d.failed)));
  const band = (W - L - R) / daily.length, bw = Math.min(24, band * 0.6);
  const y = (v: number) => T + (H - T - B) * (1 - v / max);
  const ticks = [0, max / 2, max];
  const label = (d: string, i: number) => { const dt = new Date(d + "T00:00:00"); return daily.length <= 7 ? dt.toLocaleDateString(undefined, { weekday: "short" }) : i % Math.ceil(daily.length / 8) === 0 ? dt.toLocaleDateString(undefined, { month: "numeric", day: "numeric" }) : ""; };
  // bottom-up stack, 2px surface gap between segments, 4px rounded data-end on the outer segment only
  const seg = (x: number, v0: number, v1: number, fill: string, round: boolean) => {
    const top = y(v1), bot = y(v0) - (v0 > 0 ? 2 : 0), h = Math.max(0, bot - top); if (h <= 0) return null;
    const r = round ? Math.min(4, h) : 0;
    return <path d={`M${x},${bot} V${top + r} ${r ? `a${r},${r} 0 0 1 ${r},-${r} h${bw - 2 * r} a${r},${r} 0 0 1 ${r},${r}` : `H${x + bw}`} V${bot} Z`} fill={fill} />;
  };
  return (
    <div className="card">
      <div className="row"><b>Tasks per day</b><span className="grow" />
        <span className="legend"><i style={{ background: "var(--s1)" }} /> Succeeded</span><span className="legend"><i style={{ background: "var(--crit)" }} /> Failed or interrupted</span>
        <button className="btn ghost" style={{ padding: "2px 10px" }} onClick={() => setTable(!table)}>{table ? "Chart" : "Table"}</button></div>
      {table ? (
        <table><thead><tr><th>Day</th><th>Succeeded</th><th>Failed</th><th>Cancelled</th></tr></thead>
          <tbody>{daily.map((d) => <tr key={d.day}><td>{d.day}</td><td>{d.succeeded}</td><td>{d.failed}</td><td>{d.other}</td></tr>)}</tbody></table>
      ) : (
        <svg viewBox={`0 0 ${W} ${H}`} role="img" aria-label="Tasks per day, succeeded and failed" style={{ width: "100%", height: "auto" }}>
          {ticks.map((t) => <g key={t}><line x1={L} x2={W - R} y1={y(t)} y2={y(t)} stroke="var(--grid)" strokeWidth="1" /><text x={L - 6} y={y(t) + 4} textAnchor="end" className="axis">{Math.round(t)}</text></g>)}
          {daily.map((d, i) => {
            const x = L + i * band + (band - bw) / 2, total = d.succeeded + d.failed;
            return (
              <g key={d.day} tabIndex={0} {...on(`${d.succeeded} succeeded · ${d.failed} failed`, `${d.day}${d.other ? ` · ${d.other} cancelled` : ""}`)}>
                <rect x={L + i * band} y={T} width={band} height={H - T - B} fill="transparent" />
                {seg(x, 0, d.succeeded, "var(--s1)", d.failed === 0)}
                {seg(x, d.succeeded, total, "var(--crit)", true)}
                <text x={x + bw / 2} y={H - 8} textAnchor="middle" className="axis">{label(d.day, i)}</text>
              </g>
            );
          })}
          <line x1={L} x2={W - R} y1={y(0)} y2={y(0)} stroke="var(--baseline)" strokeWidth="1" />
        </svg>
      )}
      {node}
    </div>
  );
}

function Bar({ frac, text }: { frac: number | null; text: string }) {
  return <div className="mbar"><div className="mtrack"><div className="mfill" style={{ width: `${Math.max(0, Math.min(1, frac ?? 0)) * 100}%` }} /></div><span className="mval">{text}</span></div>;
}

function Models({ models }: { models: any[] }) {
  const maxT = Math.max(1, ...models.map((m) => m.avgSeconds ?? 0));
  if (models.length === 0) return <div className="card dim">No model has run a task in this period.</div>;
  return (
    <div className="card" style={{ overflowX: "auto" }}>
      <table>
        <thead><tr><th>Model</th><th>Tasks</th><th>Finished OK</th><th>Average time</th><th>As developer</th><th>As reviewer</th><th>Refused calls</th></tr></thead>
        <tbody>{models.map((m) => {
          const fin = m.succeeded + m.failed + m.cancelled;
          return (
            <tr key={m.model}>
              <td className="mono">{m.model}</td>
              <td>{m.tasks}</td>
              <td><Bar frac={fin ? m.succeeded / fin : null} text={fin ? `${pct(m.succeeded / fin)} of ${fin}` : "—"} /></td>
              <td><Bar frac={m.avgSeconds != null ? m.avgSeconds / maxT : null} text={dur(m.avgSeconds)} /></td>
              <td>{m.devItems ? <span title="work items developed by this model">{m.devVerified}/{m.devItems} verified · {m.devReady} ready</span> : <span className="dim">—</span>}</td>
              <td>{m.reviews ? <span>{m.reviewPass} pass · {m.reviewRevise} revise</span> : <span className="dim">—</span>}</td>
              <td>{m.deniedCalls}</td>
            </tr>);
        })}</tbody>
      </table>
      <div className="dim gap">Each figure shows its sample size: with only a handful of tasks, treat a percentage as an anecdote, not a ranking. "Finished OK" means the task ended without error; whether the work was right is the verified and reviewer columns.</div>
    </div>
  );
}

function Timeline({ rows }: { rows: any[] }) {
  const { on, node } = useTip();
  if (rows.length === 0) return <div className="card dim">No work items in this period.</div>;
  const max = niceMax(Math.max(30, ...rows.map((r) => r.machineSeconds)));
  const ticks = [0, 0.25, 0.5, 0.75, 1];
  return (
    <div className="card">
      <div className="row"><span className="legend dim">Time spent by stage</span><span className="grow" />
        {Object.keys(STAGE_NAME).map((k) => <span key={k} className="legend"><i style={{ background: STAGE_COLOUR[k] }} /> {STAGE_NAME[k]}</span>)}</div>
      <div className="tl-axis"><div className="tl-name" /><div className="tl-track axis-row">{ticks.map((t) => <span key={t} style={{ left: `${t * 100}%` }}>{dur(max * t)}</span>)}</div><div className="tl-end" /></div>
      {[...rows].sort((x, y) => (x.team ?? "~").localeCompare(y.team ?? "~")).map((r, i, arr) => (
        <div key={r.id}>{(i === 0 || (arr[i - 1].team ?? "") !== (r.team ?? "")) && <div className="lane">{r.team ? `Team ${r.team}` : "Solo runs"}</div>}
        <div className="tl-row">
          <div className="tl-name"><div title={r.title}>{r.title}</div><div className="dim">{r.team ? `team ${r.team} · ` : ""}<Pill v={r.status} /></div></div>
          <div className="tl-track">
            {ticks.map((t) => <i key={t} className="tl-grid" style={{ left: `${t * 100}%` }} />)}
            <div className="tl-segs">
              {r.segments.map((s: any, i: number) => (
                <div key={i} tabIndex={0} className={"tl-seg" + (s.running ? " running" : "")} style={{ width: `${Math.max(0.6, (s.seconds / max) * 100)}%`, background: STAGE_COLOUR[s.stage] }}
                  {...on(`${s.label}: ${dur(s.seconds)}${s.running ? " (running)" : ""}`, [s.agent, s.model, s.status].filter(Boolean).join(" · "))} />
              ))}
            </div>
          </div>
          <div className="tl-end">
            <b>{dur(r.machineSeconds)}</b>
            {r.owner && (r.owner.waiting ? <div className="pill warn tl-wait">✋ waiting for you {dur(r.owner.seconds)}</div>
              : r.owner.decision ? <div className="dim">{r.owner.decision} after {dur(r.owner.seconds)}</div> : null)}
          </div>
        </div></div>
      ))}
      <div className="dim gap">Bars show machine time on one shared scale. Time spent waiting for you is shown separately so a long wait cannot hide the stages. A pulsing segment is still running.</div>
      {node}
    </div>
  );
}


/* Pipeline board: one column per work-item stage, one card per item. Everything shown is read from the same snapshot as the timeline. */
const COLS: { key: string; title: string; hint: string; statuses: string[] }[] = [
  { key: "new", title: "Created", hint: "not started", statuses: ["Created"] },
  { key: "dev", title: "Developing", hint: "agent is working", statuses: ["Developing"] },
  { key: "ver", title: "Verifying", hint: "platform tests", statuses: ["Verifying"] },
  { key: "rev", title: "In review", hint: "reviewer chain", statuses: ["Reviewing"] },
  { key: "own", title: "Ready for you", hint: "your decision", statuses: ["ReadyForOwner"] },
  { key: "fix", title: "Needs work", hint: "revise or failed", statuses: ["NeedsWork", "Failed"] },
  { key: "done", title: "Decided", hint: "you accepted or rejected", statuses: [] },
];
/* After the Owner decides, the item keeps its status (merging is done by hand), so the decision places it in "Decided". */
const colOf = (r: any) => (r.owner?.decision ? "done" : COLS.find((c) => c.statuses.includes(r.status))?.key);
const FILTERS: { key: string; label: string; test: (r: any) => boolean }[] = [
  { key: "all", label: "Everyone", test: () => true },
  { key: "wait", label: "Waiting for you", test: (r) => !!r.owner?.waiting },
  { key: "run", label: "Running now", test: (r) => ["Developing", "Verifying", "Reviewing"].includes(r.status) },
  { key: "fix", label: "Needs work", test: (r) => ["NeedsWork", "Failed"].includes(r.status) },
];
const LANE = ["var(--s1)", "var(--s2)", "var(--s3)", "#a78bfa"];

function Initial({ name }: { name: string }) {
  return <span className="avatar" aria-hidden>{(name || "?").trim().charAt(0).toUpperCase()}</span>;
}

function callout(r: any): { tone: "warn" | "bad"; text: string } | null {
  if (r.owner?.waiting) return { tone: "warn", text: `Waiting for you ${dur(r.owner.seconds)}. Review the diff and decide.` };
  if (r.owner?.decision) return null;
  if (r.status === "NeedsWork") return { tone: "bad", text: "A check or reviewer asked for changes. Re-run or edit the task." };
  if (r.status === "Failed") return { tone: "bad", text: "The run failed or was interrupted. See Evidence for the reason." };
  return null;
}

function Pipeline({ rows, go }: { rows: any[]; go: (p: string) => void }) {
  const [filter, setFilter] = useState("all");
  const [team, setTeam] = useState<string>("");
  const [sel, setSel] = useState<string | null>(null);
  const teams = Array.from(new Set(rows.map((r) => r.team).filter(Boolean))) as string[];
  const f = FILTERS.find((x) => x.key === filter)!;
  const shown = rows.filter((r) => f.test(r) && (!team || r.team === team));
  const picked = rows.find((r) => r.id === sel) ?? null;
  if (rows.length === 0) return <div className="card dim">No work items in this period. Create one on the Developer page.</div>;
  return (
    <div className="card board-wrap">
      <div className="chips">
        {FILTERS.map((x) => <button key={x.key} className={"chip" + (filter === x.key ? " on" : "")} onClick={() => setFilter(x.key)}>{x.label} <span className="count">{rows.filter(x.test).length}</span></button>)}
        {teams.length > 0 && <span className="chip-sep" />}
        {teams.map((t, i) => <button key={t} className={"chip" + (team === t ? " on" : "")} onClick={() => setTeam(team === t ? "" : t)}><i className="dot" style={{ background: LANE[i % LANE.length] }} /> {t}</button>)}
        <span className="grow" /><span className="dim">Showing {shown.length} of {rows.length} work items</span>
      </div>
      <div className="board">
        {COLS.map((c) => {
          const cards = shown.filter((r) => colOf(r) === c.key);
          return (
            <section className={"col col-" + c.key} key={c.key} aria-label={c.title}>
              <header><b>{c.title}</b><span className="count">{cards.length}</span><span className="grow" /><span className="dim">{c.hint}</span></header>
              {cards.length === 0 && <div className="empty">Nothing here</div>}
              {cards.map((r) => {
                const co = callout(r);
                return (
                  <button key={r.id} className={"wcard" + (sel === r.id ? " on" : "") + (co ? " " + co.tone : "")} onClick={() => setSel(sel === r.id ? null : r.id)}>
                    <div className="wc-title">{r.title}</div>
                    <div className="wc-meta"><Initial name={r.team ?? r.title} /><span className="dim">{r.team ? `team ${r.team}` : "solo"}</span>
                      <span className="grow" /><span className={"timechip" + (r.owner?.waiting ? " warn" : "")}>◷ {dur(r.owner?.waiting ? r.owner.seconds : r.machineSeconds)}</span></div>
                    {r.owner?.decision && <div className={"decision " + (r.owner.decision === "accepted" ? "ok" : "bad")}>{r.owner.decision === "accepted" ? "✓ Accepted" : "✖ Rejected"} after {dur(r.owner.seconds)}</div>}
                    {co && <div className={"callout " + co.tone}>{co.text}</div>}
                  </button>
                );
              })}
            </section>
          );
        })}
      </div>
      {picked && (
        <div className="detail" role="region" aria-label="Work item detail">
          <div className="row"><b>{picked.title}</b><Pill v={picked.status} /><span className="grow" /><button className="btn ghost" onClick={() => setSel(null)}>Close</button></div>
          <div className="dim">{picked.team ? `Team ${picked.team}` : "Solo run"} · machine time {dur(picked.machineSeconds)}</div>
          <div className="detail-bar">
            {picked.segments.map((sg: any, i: number) => <div key={i} className="tl-seg" style={{ flex: Math.max(1, sg.seconds), background: STAGE_COLOUR[sg.stage] }} title={`${sg.label}: ${dur(sg.seconds)}`} />)}
          </div>
          <div className="detail-stages">{picked.segments.map((sg: any, i: number) => (
            <div key={i}><span className="legend"><i style={{ background: STAGE_COLOUR[sg.stage] }} /> {sg.label}</span> <b>{dur(sg.seconds)}</b> <span className="dim">{[sg.agent, sg.model, sg.status].filter(Boolean).join(" · ")}</span></div>
          ))}</div>
          <div className="row gap"><button className="btn" onClick={() => go("Developer")}>Open in Developer</button><button className="btn ghost" onClick={() => go("Evidence")}>Open Evidence</button></div>
        </div>
      )}
    </div>
  );
}

function Policy({ policy }: { policy: any }) {
  const max = Math.max(1, ...policy.topDenied.map((d: any) => d.count));
  return (
    <div className="card">
      <div className="row"><Stat label="Allowed calls" value={String(policy.allow)} /><Stat label="Refused calls" value={String(policy.deny)} /><Stat label="Needed your approval" value={String(policy.requireApproval)} /></div>
      {policy.truncated && <div className="dim">Only the newest {policy.limit.toLocaleString()} decisions in this period are counted; older ones are left out. Choose a shorter period for exact numbers.</div>}
      {policy.topDenied.length > 0 && <>
        <h3>What was refused</h3>
        {policy.topDenied.map((d: any) => <div className="prow" key={d.tool + d.reason}><span className="mono">{d.tool}</span><span className="dim grow">{d.reason}</span><Bar frac={d.count / max} text={String(d.count)} /></div>)}
      </>}
    </div>
  );
}

export function Dashboard({ live, go }: { live: Live; go: (p: string) => void }) {
  const [hours, setHours] = useState(168);
  const [pulse, setPulse] = useState(0);
  useEffect(() => { const id = setInterval(() => setPulse((p) => p + 1), 15000); return () => clearInterval(id); }, []);
  // /insights is heavy (it checks Docker and scans evidence). Refresh it on the 15 s pulse and on events that change state,
  // but not on streamed text: a "delta" arrives for every token.
  const changes = useStateChanges(live, 1500);
  const ins = useLoad(() => get("/insights?hours=" + hours), [hours, changes, pulse]);
  const tasks = useLoad(() => get("/tasks?take=8"), [changes]);
  const d = ins.data;
  const stale = d && d.windowHours !== hours;      // refetch keeps the frame: dim, never blank
  return (
    <>
      <div className="row"><h2 style={{ margin: 0 }}>Dashboard</h2><span className="grow" />
        <label className="dim">Period <select value={hours} onChange={(e) => setHours(Number(e.target.value))}>
          <option value={24}>last 24 hours</option><option value={168}>last 7 days</option><option value={720}>last 30 days</option></select></label></div>
      <Err e={ins.error ?? tasks.error} />
      {d && (
        <div style={{ opacity: stale ? 0.55 : 1, transition: "opacity .15s" }}>
          <h3>Needs attention</h3>
          <Alerts alerts={d.alerts} go={go} />

          <div className="kpis">
            <Kpi icon="✋" label="Waiting for you" value={String(d.totals.pendingApprovals)} chip={d.totals.pendingApprovals > 0 ? { t: "needs you", c: "warn" } : { t: "clear", c: "ok" }} />
            <Kpi icon="▶" label="Running now" value={String(d.totals.active)} chip={d.totals.active > 0 ? { t: "busy", c: "warn" } : { t: "idle", c: "ok" }} />
            <Kpi icon="✓" label="Finished OK" value={pct(d.totals.successRate)} chip={d.totals.finished ? { t: `${d.totals.succeeded} of ${d.totals.finished}`, c: "plain" } : undefined} />
            <Kpi icon="◷" label="Avg task time" value={dur(d.totals.avgSeconds)} chip={{ t: `${d.totals.tasks} tasks`, c: "plain" }} />
            <Kpi icon="⛨" label="Refused calls" value={String(d.totals.deniedCalls)} chip={{ t: `${d.totals.allowedCalls} allowed`, c: "plain" }} />
          </div>
          <div className="healthrow">
            {d.health.ollama.reachable ? <span className="pill ok">● Models: {d.health.ollama.version} · {d.health.ollama.models} models</span> : <span className="pill bad">✖ Model provider not reachable</span>}
            {d.health.docker.available ? <span className="pill ok">● Docker {d.health.docker.version}</span>
              : d.health.docker.notExpected ? <span className="pill">Docker not used in this container</span>
              : <span className="pill bad">✖ Docker unavailable</span>}
            {d.health.chain.ok ? <span className="pill ok">● Evidence intact · {d.health.chain.records} records</span> : <span className="pill bad">✖ Evidence chain broken</span>}
            <span className="pill">one task runs at a time</span>
          </div>

          <h3>Pipeline</h3>
          <Pipeline rows={d.timelines} go={go} />

          <DailyChart daily={d.daily} />

          <h3>Models side by side</h3>
          <Models models={d.models} />

          <h3>Work item timeline</h3>
          <Timeline rows={d.timelines} />

          <h3>Safety: what the policy decided</h3>
          <Policy policy={d.policy} />

          {d.queue.length > 0 && <><h3>Running or waiting now</h3>
            <table><tbody>{d.queue.map((q: any) => <tr key={q.id}><td><Pill v={q.status} /></td><td>{q.kind}</td><td>{q.agent}</td><td className="mono dim">{q.model}</td><td className="grow">{q.prompt.replace(/\n/g, " ")}</td></tr>)}</tbody></table></>}
        </div>
      )}
      <h3>Recent tasks</h3>
      <table><tbody>{(tasks.data ?? []).map((t: any) => (
        <tr key={t.id}><td><Pill v={t.status} /></td><td>{t.kind}</td><td className="grow">{t.prompt.slice(0, 90).replace(/\n/g, " ")}</td><td className="dim">{t.iterations} turns · {t.toolCalls} tool calls</td><td className="dim">{when(t.createdAt)}</td></tr>
      ))}</tbody></table>
    </>
  );
}
