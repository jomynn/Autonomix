import { useCallback, useEffect, useLayoutEffect, useRef, useState } from "react";
import { href, navigate, type Page } from "./router";

/**
 * Product tour: walks through every menu entry. Each step opens the page, spotlights its sidebar link and explains it.
 * "Auto-play" advances by itself, which is what you want when screen-recording a walkthrough.
 * Start it from the "Tour" button in the header, or open any address with ?tour=1 (add &autoplay=1 to play it hands-free).
 */
type Step = { page?: Page; target: string; title: string; body: string; side?: "right" | "bottom" };

const nav = (p: Page) => `.sidebar a[href="${href(p)}"]`;

export const STEPS: Step[] = [
  { page: "Dashboard", target: ".brand", side: "right", title: "Welcome to Autonomix", body: "A control room for your AI agents: you decide what they may do, they do the work, and everything they do is recorded. This tour opens every menu in turn." },
  { page: "Dashboard", target: nav("Dashboard"), title: "Dashboard", body: "Start here. Cost, activity and what needs your attention, for a period you choose." },
  { page: "Monitor", target: nav("Monitor"), title: "Monitor", body: "Watch your teams work live: which agent is busy, what it is streaming and what it just finished." },
  { page: "NEXORA Map", target: nav("NEXORA Map"), title: "NEXORA Map", body: "A map of your agents, teams and the work moving between them, with live progress on every line." },
  { page: "Agents", target: nav("Agents"), title: "Agents", body: "Create and configure agents: their role, model and instructions. Each one is an employee with its own limits." },
  { page: "Teams", target: nav("Teams"), title: "Teams", body: "Design a team: who does the work and who reviews it, so no agent marks its own homework." },
  { page: "Schedules", target: nav("Schedules"), title: "Schedules", body: "Run work on a timetable, such as a nightly review or a weekly report, without anyone starting it." },
  { page: "MCP servers", target: nav("MCP servers"), title: "MCP servers", body: "Connect outside tools through the Model Context Protocol, for example a game editor or a database." },
  { page: "MCP gateway", target: nav("MCP gateway"), title: "MCP gateway", body: "The checkpoint between agents and those tools. Every call is checked against policy and audited." },
  { page: "Agent wiki", target: nav("Agent wiki"), title: "Agent wiki", body: "Per-agent memory written as notes. Agents keep what they learned and read it back next time." },
  { page: "Chat", target: nav("Chat"), title: "Chat", body: "Talk to an agent directly and watch its answer and tool use arrive as it happens." },
  { page: "Developer", target: nav("Developer"), title: "Developer", body: "Work items for software changes: describe the change, let a team build it, review the diff." },
  { page: "Kickoff", target: nav("Kickoff"), title: "Kickoff", body: "Have a team review a project kickoff document and return findings before work starts." },
  { page: "Approvals", target: nav("Approvals"), title: "Approvals", body: "Risky actions wait here for your decision. A badge counts what is waiting for you." },
  { page: "Evidence", target: nav("Evidence"), title: "Evidence", body: "The record of what really happened. Claims are separated from what was observed, executed and verified." },
  { page: "Access", target: nav("Access"), title: "Access & keys", body: "Issue access tokens for scripts and tools, and manage provider keys. The Owner token never goes in a URL." },
  { page: "Settings", target: nav("Settings"), title: "Settings", body: "Switch features on or off, set budgets and adjust how the system behaves." },
  { page: "Dashboard", target: ".search", side: "bottom", title: "Search anywhere", body: "Find work items, agents, teams and tasks from any page. Press Cmd+K or Ctrl+K to jump to it." },
  { page: "Dashboard", target: ".bell", side: "bottom", title: "Approvals bell", body: "Shows how many decisions are waiting. Click it to open Approvals." },
  { page: "Dashboard", target: ".tb-tools button.btn", side: "bottom", title: "New work item", body: "Start a piece of work from anywhere. That is the tour. Replay it any time with the Tour button." },
];

const DWELL_MS = 6000;
const PAD = 6;

export function Tour({ onClose, autoplay }: { onClose: () => void; autoplay: boolean }) {
  const [i, setI] = useState(0);
  const [auto, setAuto] = useState(autoplay);
  const [rect, setRect] = useState<DOMRect | null>(null);
  const card = useRef<HTMLDivElement>(null);
  const [pos, setPos] = useState<{ left: number; top: number }>({ left: 24, top: 24 });
  const step = STEPS[i];
  const last = i === STEPS.length - 1;

  // Open the page for this step.
  useEffect(() => { if (step.page) navigate(href(step.page)); }, [step]);

  // Find and follow the target, since the page may need a moment to render and the window can resize.
  const measure = useCallback(() => {
    const el = document.querySelector(step.target);
    setRect(el ? el.getBoundingClientRect() : null);
  }, [step]);
  useEffect(() => {
    measure();
    const id = setInterval(measure, 250);
    window.addEventListener("resize", measure);
    return () => { clearInterval(id); window.removeEventListener("resize", measure); };
  }, [measure]);

  // Place the card beside the target.
  useLayoutEffect(() => {
    const c = card.current; if (!c) return;
    const w = c.offsetWidth, h = c.offsetHeight, vw = window.innerWidth, vh = window.innerHeight;
    let left: number, top: number;
    if (rect) {
      if (step.side === "bottom") { left = rect.left + rect.width / 2 - w / 2; top = rect.bottom + PAD + 12; }
      else { left = rect.right + PAD + 14; top = rect.top + rect.height / 2 - h / 2; }
    } else { left = (vw - w) / 2; top = (vh - h) / 2; }
    setPos({ left: Math.max(12, Math.min(left, vw - w - 12)), top: Math.max(12, Math.min(top, vh - h - 12)) });
  }, [rect, step, i]);

  const next = useCallback(() => setI((n) => Math.min(n + 1, STEPS.length - 1)), []);
  const prev = useCallback(() => setI((n) => Math.max(n - 1, 0)), []);

  useEffect(() => {
    if (!auto) return;
    const t = setTimeout(last ? onClose : next, DWELL_MS);
    return () => clearTimeout(t);
  }, [auto, i, last, next, onClose]);

  useEffect(() => {
    const k = (e: KeyboardEvent) => {
      if (e.key === "Escape") onClose();
      else if (e.key === "ArrowRight") next();
      else if (e.key === "ArrowLeft") prev();
    };
    window.addEventListener("keydown", k);
    return () => window.removeEventListener("keydown", k);
  }, [next, prev, onClose]);

  return (
    <div className="tour" role="dialog" aria-modal="true" aria-label="Product tour">
      <div className="tour-block" />
      {rect && <div className="tour-spot" style={{ left: rect.left - PAD, top: rect.top - PAD, width: rect.width + PAD * 2, height: rect.height + PAD * 2 }} />}
      <div className="tour-card" ref={card} style={pos}>
        <div className="tour-count">Step {i + 1} of {STEPS.length}</div>
        <h3>{step.title}</h3>
        <p>{step.body}</p>
        {auto && <div className="tour-bar" key={i}><span style={{ animationDuration: DWELL_MS + "ms" }} /></div>}
        <div className="tour-actions">
          <button className="tour-link" onClick={onClose}>Skip tour</button>
          <span className="grow" />
          <button className="tour-link" onClick={() => setAuto((a) => !a)}>{auto ? "Pause" : "Auto-play"}</button>
          <button className="tour-btn" onClick={prev} disabled={i === 0}>Back</button>
          <button className="tour-btn primary" onClick={last ? onClose : next}>{last ? "Finish" : "Next"}</button>
        </div>
      </div>
    </div>
  );
}
