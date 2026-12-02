import { useEffect, useRef, useState } from "react";
import { ApiError } from "./api";

export function Pill({ v }: { v: string | null | undefined }) {
  const s = v ?? "";
  const cls = ["Succeeded", "ReadyForOwner", "Approved", "accepted", "pass", "Verified"].includes(s) ? "ok"
    : ["Failed", "TimedOut", "Rejected", "rejected", "revise", "NeedsWork", "Cancelled", "Interrupted", "Expired", "Drifted"].includes(s) ? "bad"
    : ["Running", "Developing", "Verifying", "Reviewing", "WaitingApproval", "Pending", "Queued"].includes(s) ? "warn" : "info";
  return <span className={"pill " + cls}>{s || "—"}</span>;
}

export function Err({ e }: { e: unknown }) {
  if (!e) return null;
  const msg = e instanceof ApiError ? e.message : e instanceof Error ? e.message : String(e);
  return <div className="err">{msg}</div>;
}

/** Runs an async action with an error state, so every button reports failures instead of failing silently. */
export function useAction() {
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const run = async (f: () => Promise<unknown>) => {
    setBusy(true); setError(null);
    try { await f(); } catch (e) { setError(e); } finally { setBusy(false); }
  };
  return { error, busy, run, clear: () => setError(null) };
}

/** Loads data and reloads when `deps` change or the returned `reload` is called. */
export function useLoad<T>(f: () => Promise<T>, deps: unknown[]) {
  const [data, setData] = useState<T | null>(null);
  const [error, setError] = useState<unknown>(null);
  const ref = useRef(f); ref.current = f;
  // Only the newest request may update the state, so a slow, older response cannot overwrite fresher data.
  const seq = useRef(0);
  const reload = () => {
    const n = ++seq.current;
    return ref.current().then((d) => { if (n === seq.current) { setData(d); setError(null); } }, (e) => { if (n === seq.current) setError(e); });
  };
  useEffect(() => { void reload(); }, deps); // eslint-disable-line react-hooks/exhaustive-deps
  return { data, error, reload };
}

export const when = (s?: string | null) => (s ? new Date(s).toLocaleString() : "—");

/**
 * Counts live events that change state (everything except streamed "delta" text) and exposes that count at most once per `ms`.
 * It throttles rather than debounces: the first change reloads at once, later ones within `ms` are batched into one trailing
 * reload, and no change is ever dropped, however many tokens stream in between.
 */
export function useStateChanges(live: { tick: number; last?: { name: string } }, ms: number) {
  const [value, setValue] = useState(0);
  const count = useRef(0);
  const lastFire = useRef(0);
  const timer = useRef<ReturnType<typeof setTimeout> | null>(null);
  useEffect(() => {
    if (!live.last || live.last.name === "delta") return;
    count.current++;
    const fire = () => { lastFire.current = Date.now(); timer.current = null; setValue(count.current); };
    const wait = ms - (Date.now() - lastFire.current);
    if (wait <= 0) fire();
    else if (!timer.current) timer.current = setTimeout(fire, wait);
  }, [live.tick]); // eslint-disable-line react-hooks/exhaustive-deps
  useEffect(() => () => { if (timer.current) clearTimeout(timer.current); }, []);
  return value;
}
