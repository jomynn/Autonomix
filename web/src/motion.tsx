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
