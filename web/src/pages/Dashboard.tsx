import { useEffect, useState } from "react";
import { get, post } from "../api";
import { Err, Pill, useAction, useLoad, useStateChanges, when } from "../ui";
import type { Live } from "../App";
import { setQuery, type Route } from "../router";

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


/* Pipeline board: one column per work-item stage, one card per item. Everything shown is read from the same snapshot as the timeline.
   Dragging a card does not set a status: a drop runs the same platform action as the Developer page buttons (start, verify, review,
   Owner decision), and only the moves that action allows. The card moves when the platform reports the new status. */
type Col = { key: string; title: string; hint: string; statuses: string[]; colour: string };
const COLS: Col[] = [
  { key: "new", title: "Created", hint: "not started", statuses: ["Created"], colour: "var(--st-new)" },
  { key: "dev", title: "Developing", hint: "agent is working", statuses: ["Developing"], colour: "var(--s1)" },
  { key: "ver", title: "Verifying", hint: "platform tests", statuses: ["Verifying"], colour: "var(--s2)" },
  { key: "rev", title: "In review", hint: "reviewer chain", statuses: ["Reviewing"], colour: "var(--s3)" },
  { key: "own", title: "Ready for you", hint: "your decision", statuses: ["ReadyForOwner"], colour: "var(--warn)" },
  { key: "fix", title: "Needs work", hint: "revise or failed", statuses: ["NeedsWork", "Failed"], colour: "var(--crit)" },
  { key: "done", title: "Decided", hint: "you accepted or rejected", statuses: [], colour: "var(--ok)" },
];
/* After the Owner decides, the item keeps its status (merging is done by hand), so the decision places it in "Decided". */
const colOf = (r: any) => (r.owner?.decision ? "done" : COLS.find((c) => c.statuses.includes(r.status))?.key);

/* Team identity: a categorical set kept apart from the stage hues (validated against the card surface, dark mode).
   Assigned by team name in a fixed order, so a filter never repaints a team. */
const TEAM_COLOURS = ["#9a7cf0", "#e0609e", "#8a9a1e", "#c27ad8"];
const SOLO_COLOUR = "#6b7686";

type Move = { action: "start" | "verify" | "review" | "decide"; label: string };
/** What dropping this card on a column would do, or why it cannot. Mirrors the server's own rules, conservatively. */
function moveFor(r: any, to: string): Move | { no: string } {
  const from = colOf(r);
  if (from === to) return { no: "already here" };
  if (r.owner?.decision) return { no: "you already decided this item" };
  if (["dev", "ver", "rev"].includes(from!)) return { no: "a run is in progress; wait for it to finish" };
  const developed = r.segments.some((s: any) => s.stage === "develop");
  const lastVerify = [...r.segments].reverse().find((s: any) => s.stage === "verify");
  switch (to) {
    case "dev": return ["Created", "NeedsWork", "Failed"].includes(r.status) ? { action: "start", label: r.status === "Created" ? "Start the developer" : "Run the developer again" } : { no: "only a new item or one that needs work can be developed" };
    case "ver": return developed ? { action: "verify", label: "Re-run the platform tests" } : { no: "nothing to verify yet: start the developer first" };
    case "rev": return lastVerify?.status === "passed" ? { action: "review", label: "Ask the reviewers" } : { no: "review needs passing platform tests first" };
    case "done": return ["ReadyForOwner", "NeedsWork", "Failed"].includes(r.status) ? { action: "decide", label: "Accept or reject" } : { no: "nothing to decide yet" };
    case "own": return { no: "only the platform moves an item here, after its tests and reviews" };
    case "fix": return { no: "only the platform moves an item here" };
    case "new": return { no: "an item cannot go back to Created" };
  }
  return { no: "not a valid move" };
}
const isMove = (m: Move | { no: string }): m is Move => "action" in m;

const FILTERS: { key: string; label: string; test: (r: any) => boolean }[] = [
  { key: "all", label: "Everyone", test: () => true },
  { key: "wait", label: "Waiting for you", test: (r) => !!r.owner?.waiting },
  { key: "run", label: "Running now", test: (r) => ["Developing", "Verifying", "Reviewing"].includes(r.status) },
  { key: "fix", label: "Needs work", test: (r) => ["NeedsWork", "Failed"].includes(r.status) && !r.owner?.decision },
];

function Initial({ name, colour }: { name: string; colour: string }) {
  return <span className="avatar" aria-hidden style={{ background: colour }}>{(name || "?").trim().charAt(0).toUpperCase()}</span>;
}

function callout(r: any): { tone: "warn" | "bad"; text: string } | null {
  if (r.owner?.decision) return null;
  if (r.owner?.waiting) return { tone: "warn", text: `Waiting for you ${dur(r.owner.seconds)}. Review the diff and decide.` };
  if (r.status === "NeedsWork") return { tone: "bad", text: "A check or reviewer asked for changes. Drag to Developing to run again." };
  if (r.status === "Failed") return { tone: "bad", text: "The run failed or was interrupted. See Evidence for the reason." };
  return null;
}

function DecideDialog({ r, onClose, onDone, go }: { r: any; onClose: () => void; onDone: () => void; go: (p: string) => void }) {
  const [note, setNote] = useState("");
  const act = useAction();
  const canAccept = r.status === "ReadyForOwner";
  const decide = (accept: boolean) => act.run(async () => { await post(`/work-items/${r.id}/owner-decision`, { accept, note }); onDone(); });
  return (
    <div className="modal-back" onClick={onClose}>
      <div className="modal" role="dialog" aria-modal="true" aria-label={`Decide ${r.title}`} onClick={(e) => e.stopPropagation()}>
        <h3 style={{ marginTop: 0 }}>Your decision</h3>
        <b>{r.title}</b>
        <div className="dim">{r.team ? `Team ${r.team}` : "Solo run"} · status {r.status}</div>
        {!canAccept && <div className="callout bad gap">This item did not pass its checks, so it can only be rejected.</div>}
        <p className="dim">Accepting records your decision; nothing is merged or pushed. You merge the branch yourself. <button className="linkbtn" onClick={() => go(`/developer/${r.id}`)}>Read the diff on the Developer page</button> before you decide.</p>
        <textarea placeholder="Note (optional): why you accept or reject" value={note} onChange={(e) => setNote(e.target.value)} autoFocus />
        <Err e={act.error} />
        <div className="row gap"><button className="btn ghost" onClick={onClose}>Cancel</button><span className="grow" />
          <button className="btn bad" disabled={act.busy} onClick={() => decide(false)}>Reject</button>
          {canAccept && <button className="btn ok" disabled={act.busy} onClick={() => decide(true)}>Accept</button>}</div>
      </div>
    </div>
  );
}

function Pipeline({ rows, go, onChanged, sel, setSel }: { rows: any[]; go: (p: string) => void; onChanged: () => void; sel: string | null; setSel: (id: string | null) => void }) {
  const [filter, setFilter] = useState("all");
  const [team, setTeam] = useState<string>("");
  const [drag, setDrag] = useState<any>(null);
  const [over, setOver] = useState<string | null>(null);
  const [busy, setBusy] = useState<Record<string, string>>({});
  const [deciding, setDeciding] = useState<any>(null);
  const [note, setNote] = useState<{ tone: "ok" | "bad"; text: string } | null>(null);
  const teams = Array.from(new Set(rows.map((r) => r.team).filter(Boolean))).sort() as string[];
  const teamColour = (t?: string | null) => (t ? TEAM_COLOURS[teams.indexOf(t) % TEAM_COLOURS.length] : SOLO_COLOUR);
  const f = FILTERS.find((x) => x.key === filter)!;
  const shown = rows.filter((r) => f.test(r) && (!team || r.team === team));
  const picked = rows.find((r) => r.id === sel) ?? null;

  // A pending marker clears when the platform reports a different column for the card.
  const [pendingFrom, setPendingFrom] = useState<Record<string, string>>({});
  useEffect(() => {
    const left = Object.fromEntries(Object.entries(pendingFrom).filter(([id, from]) => rows.find((r) => r.id === id) && colOf(rows.find((r) => r.id === id)) === from));
    if (Object.keys(left).length !== Object.keys(pendingFrom).length) {
      setPendingFrom(left);
      setBusy((b) => Object.fromEntries(Object.entries(b).filter(([id]) => id in left)));
    }
  }, [rows]);

  const run = async (r: any, m: Move) => {
    if (m.action === "decide") { setDeciding(r); return; }
    setBusy((b) => ({ ...b, [r.id]: m.label + "…" }));
    setPendingFrom((p) => ({ ...p, [r.id]: colOf(r)! }));
    setNote(null);
    try {
      await post(`/work-items/${r.id}/${m.action}`);
      setNote({ tone: "ok", text: `${m.label}: "${r.title}"` });
    } catch (e: any) {
      setBusy((b) => { const { [r.id]: _, ...rest } = b; return rest; });
      setPendingFrom((p) => { const { [r.id]: _, ...rest } = p; return rest; });
      setNote({ tone: "bad", text: `Could not ${m.label.toLowerCase()}: ${e?.message ?? e}` });
    }
    onChanged();
  };

  if (rows.length === 0) return <div className="card dim">No work items in this period. Create one with "+ New work item".</div>;
  return (
    <div className="card board-wrap">
      <div className="chips">
        {FILTERS.map((x) => <button key={x.key} className={"chip" + (filter === x.key ? " on" : "")} onClick={() => setFilter(x.key)}>{x.label} <span className="count">{rows.filter(x.test).length}</span></button>)}
        {teams.length > 0 && <span className="chip-sep" />}
        {teams.map((t) => <button key={t} className={"chip" + (team === t ? " on" : "")} onClick={() => setTeam(team === t ? "" : t)}><i className="dot" style={{ background: teamColour(t) }} /> {t}</button>)}
        <span className="grow" /><span className="dim">Drag a card to run the next step · {shown.length} of {rows.length} work items</span>
      </div>
      {note && <div className={"flash " + note.tone} role="status">{note.tone === "ok" ? "✓" : "✖"} {note.text}</div>}
      <div className={"board" + (drag ? " dragging" : "")}>
        {COLS.map((c) => {
          const cards = shown.filter((r) => colOf(r) === c.key);
          const m = drag ? moveFor(drag, c.key) : null;
          const ok = m && isMove(m);
          const state = !drag || colOf(drag) === c.key ? "" : ok ? " drop-ok" : " drop-no";
          return (
            <section className={"col col-" + c.key + state + (over === c.key && ok ? " drop-over" : "")} key={c.key} aria-label={c.title}
              style={{ ["--col" as any]: c.colour }}
              onDragOver={(e) => { if (ok) { e.preventDefault(); e.dataTransfer.dropEffect = "move"; setOver(c.key); } }}
              onDragLeave={() => setOver((o) => (o === c.key ? null : o))}
              onDrop={(e) => { e.preventDefault(); const r = drag; setDrag(null); setOver(null); if (r && m && isMove(m)) void run(r, m); }}>
              <header><i className="col-dot" /><b>{c.title}</b><span className="count">{cards.length}</span><span className="grow" /><span className="dim">{c.hint}</span></header>
              {drag && m && colOf(drag) !== c.key && <div className={"drop-hint" + (ok ? " ok" : "")}>{ok ? `Drop: ${(m as Move).label}` : `⊘ ${(m as { no: string }).no}`}</div>}
              {cards.length === 0 && !drag && <div className="empty">Nothing here</div>}
              {cards.map((r) => {
                const co = callout(r);
                const tc = teamColour(r.team);
                const movable = COLS.some((x) => isMove(moveFor(r, x.key)));
                return (
                  <button key={r.id} draggable={movable && !busy[r.id]} style={{ ["--team" as any]: tc }}
                    className={"wcard" + (sel === r.id ? " on" : "") + (co ? " " + co.tone : "") + (busy[r.id] ? " busy" : "") + (drag?.id === r.id ? " lifted" : "")}
                    onClick={() => setSel(sel === r.id ? null : r.id)}
                    onDragStart={(e) => { e.dataTransfer.setData("text/plain", r.id); e.dataTransfer.effectAllowed = "move"; setDrag(r); }}
                    onDragEnd={() => { setDrag(null); setOver(null); }}
                    title={movable ? "Drag to another column to run the next step" : undefined}>
                    <div className="wc-title">{movable && <span className="grip" aria-hidden>⋮⋮</span>}{r.title}</div>
                    <div className="wc-meta"><Initial name={r.team ?? "solo"} colour={tc} /><span className="dim">{r.team ? `team ${r.team}` : "solo"}</span>
                      <span className="grow" /><span className={"timechip" + (r.owner?.waiting ? " warn" : "")}>◷ {dur(r.owner?.waiting ? r.owner.seconds : r.machineSeconds)}</span></div>
                    {busy[r.id] && <div className="wc-busy"><span className="spin" aria-hidden /> {busy[r.id]}</div>}
                    {r.owner?.decision && <div className={"decision " + (r.owner.decision === "accepted" ? "ok" : "bad")}>{r.owner.decision === "accepted" ? "✓ Accepted" : "✖ Rejected"} after {dur(r.owner.seconds)}</div>}
                    {co && !busy[r.id] && <div className={"callout " + co.tone}>{co.text}</div>}
                  </button>
                );
              })}
            </section>
          );
        })}
      </div>
      {picked && (
        <div className="detail" role="region" aria-label="Work item detail" style={{ ["--team" as any]: teamColour(picked.team) }}>
          <div className="row"><b>{picked.title}</b><Pill v={picked.status} /><span className="grow" /><button className="btn ghost" onClick={() => setSel(null)}>Close</button></div>
          <div className="dim">{picked.team ? `Team ${picked.team}` : "Solo run"} · machine time {dur(picked.machineSeconds)}</div>
          <div className="detail-bar">
            {picked.segments.map((sg: any, i: number) => <div key={i} className="tl-seg" style={{ flex: Math.max(1, sg.seconds), background: STAGE_COLOUR[sg.stage] }} title={`${sg.label}: ${dur(sg.seconds)}`} />)}
          </div>
          <div className="detail-stages">{picked.segments.map((sg: any, i: number) => (
            <div key={i}><span className="legend"><i style={{ background: STAGE_COLOUR[sg.stage] }} /> {sg.label}</span> <b>{dur(sg.seconds)}</b> <span className="dim">{[sg.agent, sg.model, sg.status].filter(Boolean).join(" · ")}</span></div>
          ))}</div>
          <div className="row gap" role="group" aria-label="Move to">
            <span className="dim">Move to:</span>
            {COLS.map((c) => { const m = moveFor(picked, c.key); return isMove(m)
              ? <button key={c.key} className="btn ghost movebtn" style={{ ["--col" as any]: c.colour }} disabled={!!busy[picked.id]} onClick={() => void run(picked, m)}>{c.title} · {m.label}</button>
              : null; })}
            {!COLS.some((c) => isMove(moveFor(picked, c.key))) && <span className="dim">no moves right now</span>}
            <span className="grow" /><button className="btn ghost" onClick={() => go(`/developer/${picked.id}`)}>Open in Developer</button><button className="btn ghost" onClick={() => go("Evidence")}>Open Evidence</button>
          </div>
        </div>
      )}
      {deciding && <DecideDialog r={deciding} go={go} onClose={() => setDeciding(null)} onDone={() => { setDeciding(null); setNote({ tone: "ok", text: `Decision recorded for "${deciding.title}"` }); onChanged(); }} />}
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

const PERIODS: Record<string, number> = { "24h": 24, "7d": 168, "30d": 720 };

export function Dashboard({ live, go, route }: { live: Live; go: (p: string) => void; route: Route }) {
  // The address holds the view: /dashboard?period=24h|7d|30d&item=<workItemId>.
  const hours = PERIODS[route.query.get("period") ?? ""] ?? 168;
  const setHours = (h: number) => setQuery({ period: h === 168 ? null : Object.keys(PERIODS).find((k) => PERIODS[k] === h) });
  const item = route.query.get("item");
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
          <Pipeline rows={d.timelines} go={go} onChanged={() => void ins.reload()} sel={item} setSel={(id) => setQuery({ item: id })} />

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
