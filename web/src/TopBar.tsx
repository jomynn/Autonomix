import { useEffect, useMemo, useRef, useState } from "react";
import { get } from "./api";

export type Hit = { kind: "Work item" | "Agent" | "Team" | "Task"; id: string; title: string; sub: string; page: string };
const mac = typeof navigator !== "undefined" && /Mac/i.test(navigator.platform);

/** Header bar: search across work items, agents, teams and recent tasks, a "new work item" shortcut and the approvals bell. */
export function TopBar({ pending, onOpen, onNew, onBell, onTour }: { pending: number; onTour: () => void; onOpen: (h: Hit) => void; onNew: () => void; onBell: () => void }) {
  const [q, setQ] = useState("");
  const [open, setOpen] = useState(false);
  const [all, setAll] = useState<Hit[] | null>(null);
  const [cur, setCur] = useState(0);
  const input = useRef<HTMLInputElement>(null);

  // Load once per focus so results are fresh without polling.
  const load = async () => {
    try {
      const [wi, ag, tm, tk] = await Promise.all([get("/work-items"), get("/agents"), get("/teams"), get("/tasks?take=40")]);
      setAll([
        ...wi.map((x: any) => ({ kind: "Work item", id: x.id, title: x.title, sub: x.status, page: "Developer" })),
        ...ag.map((x: any) => ({ kind: "Agent", id: x.id, title: x.name, sub: `${x.role} · ${x.model}`, page: "Agents" })),
        ...tm.map((x: any) => ({ kind: "Team", id: x.id, title: x.name, sub: `${x.reviewerAgentIds.length} reviewer(s)`, page: "Teams" })),
        ...tk.map((x: any) => ({ kind: "Task", id: x.id, title: x.prompt.slice(0, 80).replace(/\n/g, " "), sub: `${x.kind} · ${x.status}`, page: "Evidence" })),
      ]);
    } catch { setAll([]); }
  };

  useEffect(() => {
    const k = (e: KeyboardEvent) => { if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === "k") { e.preventDefault(); input.current?.focus(); } };
    window.addEventListener("keydown", k);
    return () => window.removeEventListener("keydown", k);
  }, []);

  const hits = useMemo(() => {
    const t = q.trim().toLowerCase();
    if (!t || !all) return [];
    return all.filter((h) => (h.title + " " + h.sub + " " + h.kind).toLowerCase().includes(t)).slice(0, 12);
  }, [q, all]);
  useEffect(() => setCur(0), [q]);

  const pick = (h: Hit) => { setOpen(false); setQ(""); input.current?.blur(); onOpen(h); };
  const onKey = (e: React.KeyboardEvent) => {
    if (e.key === "ArrowDown") { e.preventDefault(); setCur((c) => Math.min(c + 1, hits.length - 1)); }
    else if (e.key === "ArrowUp") { e.preventDefault(); setCur((c) => Math.max(c - 1, 0)); }
    else if (e.key === "Enter" && hits[cur]) pick(hits[cur]);
    else if (e.key === "Escape") { setOpen(false); input.current?.blur(); }
  };

  return (
    <div className="tb-tools">
      <div className="search">
        <svg className="ico" viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" aria-hidden="true"><circle cx="11" cy="11" r="6.5" /><path d="M16 16l4.5 4.5" /></svg>
        <input ref={input} value={q} placeholder="Search work items, agents, teams, tasks" aria-label="Search" role="combobox" aria-expanded={open && q.trim() !== ""} aria-controls="search-results"
          onChange={(e) => setQ(e.target.value)} onFocus={() => { setOpen(true); void load(); }} onBlur={() => setTimeout(() => setOpen(false), 120)} onKeyDown={onKey} />
        <kbd>{mac ? "⌘" : "Ctrl"} K</kbd>
        {open && q.trim() !== "" && (
          <div className="results" id="search-results" role="listbox">
            {all === null && <div className="dim r-empty">Searching…</div>}
            {all !== null && hits.length === 0 && <div className="dim r-empty">No match for "{q}"</div>}
            {hits.map((h, i) => (
              <div key={h.kind + h.id} role="option" aria-selected={i === cur} className={"r-item" + (i === cur ? " cur" : "")} onMouseDown={(e) => { e.preventDefault(); pick(h); }} onMouseEnter={() => setCur(i)} style={{ "--i": i } as React.CSSProperties}>
                <span className="r-kind">{h.kind}</span><span className="r-title">{h.title}</span><span className="dim r-sub">{h.sub}</span>
              </div>
            ))}
          </div>
        )}
      </div>
      <span className="grow" />
      <button className="bell" onClick={onBell} aria-label={pending > 0 ? `${pending} approvals waiting` : "No approvals waiting"} title={pending > 0 ? `${pending} waiting for you` : "Nothing waiting for you"}>
        <svg className={"ico" + (pending > 0 ? " ring" : "")} key={pending} viewBox="0 0 24 24" width="20" height="20" fill="none" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d="M6 17V11a6 6 0 0112 0v6l1.5 2h-15zM10 21h4" /></svg>
        {pending > 0 && <span className="bell-n" key={pending}>{pending}</span>}
      </button>
      <button className="tour-start" onClick={onTour}>Tour</button>
      <button className="btn" onClick={onNew}>+ New work item</button>
      <span className="me" title="Signed in as the Owner" aria-label="Signed in as the Owner">O</span>
    </div>
  );
}
