import { useEffect, useRef, useState } from "react";

const reduced = () => typeof window !== "undefined" && window.matchMedia("(prefers-reduced-motion: reduce)").matches;

/** Counts up each time `value` changes, but not on the first render. Use the count as a React key to replay a CSS animation. */
export function useChanged(value: unknown): number {
  const prev = useRef(value);
  const n = useRef(0);
  if (prev.current !== value) { prev.current = value; n.current++; }
  return n.current;
}

/**
 * A live value: when it changes it flashes a soft tint, and a number rolls from the old value to the new one.
 * "26s", "100%" and "$0.12" keep their text around the number. Anything else just flashes.
 */
const NUM = /^(\D*?)(-?\d+(?:\.\d+)?)(\D*)$/;
export function Ticker({ value }: { value: string | number }) {
  const text = String(value);
  const changed = useChanged(text);
  const [shown, setShown] = useState(text);
  const from = useRef(text);
  useEffect(() => {
    const a = NUM.exec(from.current), b = NUM.exec(text);
    if (!a || !b || a[1] !== b[1] || a[3] !== b[3] || reduced()) { from.current = text; setShown(text); return; }
    const x = parseFloat(a[2]), y = parseFloat(b[2]), dec = (b[2].split(".")[1] ?? "").length;
    const t0 = performance.now(), dur = 500;
    let id = 0;
    const step = (t: number) => {
      const k = Math.min(1, (t - t0) / dur), e = 1 - Math.pow(1 - k, 3);
      setShown(b[1] + (x + (y - x) * e).toFixed(dec) + b[3]);
      if (k < 1) id = requestAnimationFrame(step); else from.current = text;
    };
    id = requestAnimationFrame(step);
    return () => { cancelAnimationFrame(id); from.current = text; };
  }, [text]);
  return <span key={changed} className={changed ? "m-flash" : undefined}>{shown}</span>;
}

/** The ids that appeared after the first load, so only genuinely new rows animate in (not the whole list on arrival). */
export function useNewIds(ids: (string | number)[], ready: boolean): Set<string | number> {
  const seen = useRef<Set<string | number> | null>(null);
  const fresh = useRef(new Set<string | number>());
  if (ready) {
    if (seen.current === null) seen.current = new Set(ids);
    else for (const id of ids) if (!seen.current.has(id)) { seen.current.add(id); fresh.current.add(id); }
  }
  return fresh.current;
}

/** Loading placeholder: shimmering bars that hold the layout, in place of the text "Loading…". */
export function Skeleton({ lines = 3, label = "Loading" }: { lines?: number; label?: string }) {
  return (
    <div className="skel" role="status" aria-label={label}>
      {Array.from({ length: lines }, (_, i) => <span key={i} className="skel-bar" style={{ width: `${92 - ((i * 17) % 40)}%` }} />)}
    </div>
  );
}

export type Conn = "live" | "reconnecting" | "offline";
/** Small status light for the live event stream: breathes when live, blinks while reconnecting, still when offline. */
export function ConnDot({ state }: { state: Conn }) {
  const label = state === "live" ? "Live updates on" : state === "reconnecting" ? "Reconnecting…" : "Live updates off";
  return <div className={"conn " + state} role="status" title={label}><i className="conn-dot" aria-hidden /></div>;
}

/** A ring that fills as the next scheduled run gets closer. Redraws every 15 s; `at` is the next run, `everyMin` the interval. */
export function Countdown({ at, everyMin }: { at: string | null | undefined; everyMin: number }) {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => { const id = setInterval(() => setNow(Date.now()), 15000); return () => clearInterval(id); }, []);
  if (!at) return null;
  const left = Math.max(0, new Date(at).getTime() - now), total = Math.max(1, everyMin) * 60000;
  const frac = Math.min(1, 1 - left / total), mins = Math.ceil(left / 60000);
  const C = 2 * Math.PI * 8;
  return (
    <span className="cd" title={left <= 0 ? "due now" : `next run in about ${mins} min`}>
      <svg viewBox="0 0 20 20" width="18" height="18" aria-hidden><circle cx="10" cy="10" r="8" className="cd-track" /><circle cx="10" cy="10" r="8" className="cd-fill" strokeDasharray={C} strokeDashoffset={C * (1 - frac)} transform="rotate(-90 10 10)" /></svg>
      <span className="dim">{left <= 0 ? "due now" : `in ${mins} min`}</span>
    </span>
  );
}

/** Three bouncing dots, shown while the agent is working and has not streamed any text yet. */
export function Typing() { return <span className="typing" role="status" aria-label="The agent is working"><i /><i /><i /></span>; }

/** A check mark that draws itself. */
export function CheckDraw() {
  return <svg className="check-draw" viewBox="0 0 24 24" width="22" height="22" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round" aria-hidden><circle cx="12" cy="12" r="10" pathLength={1} /><path d="M7 12.5l3.2 3.2L17 9" pathLength={1} /></svg>;
}

/** The Owner's own "reduce motion" switch, on top of the operating system setting. Kept in this browser. */
const MKEY = "autonomix.motion";
export const applyMotionPref = () => { document.documentElement.dataset.motion = localStorage.getItem(MKEY) === "off" ? "off" : "on"; };
export function MotionToggle() {
  const [off, setOff] = useState(() => localStorage.getItem(MKEY) === "off");
  return (
    <label className="switch-row">
      <input type="checkbox" role="switch" checked={!off} onChange={(e) => { localStorage.setItem(MKEY, e.target.checked ? "on" : "off"); setOff(!e.target.checked); applyMotionPref(); }} />
      <span className="switch" aria-hidden><i /></span>
      <span><b>Animations</b> <span className="dim">{off ? "off in this browser" : "on (the system's reduce-motion setting still applies)"}</span></span>
    </label>
  );
}
