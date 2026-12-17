import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { ApiError } from "./api";
import { useChanged } from "./motion";

export function Pill({ v }: { v: string | null | undefined }) {
  const s = v ?? "";
  const cls = ["Succeeded", "ReadyForOwner", "Approved", "accepted", "pass", "Verified"].includes(s) ? "ok"
    : ["Failed", "TimedOut", "Rejected", "rejected", "revise", "NeedsWork", "Cancelled", "Interrupted", "Expired", "Drifted"].includes(s) ? "bad"
    : ["Running", "Developing", "Verifying", "Reviewing", "WaitingApproval", "Pending", "Queued"].includes(s) ? "warn" : "info";
  const changed = useChanged(s);
  return <span key={changed} className={"pill " + cls + (changed ? " m-pill" : "") + (s === "Running" ? " m-live" : "")}>{s || "—"}</span>;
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

/**
 * Classic dialog: title bar with a close button, scrolling body and an optional footer for the actions.
 * Escape and the close button call onClose; a click on the backdrop does too, unless the dialog holds a form
 * (closeOnBackdrop={false}) so a stray click cannot throw away what was typed. Focus moves into the dialog,
 * Tab stays inside it, and focus goes back to where it was when the dialog closes.
 */
export function Modal({ title, onClose, children, footer, wide, closeOnBackdrop = true }:
  { title: ReactNode; onClose: () => void; children: ReactNode; footer?: ReactNode; wide?: boolean; closeOnBackdrop?: boolean }) {
  const box = useRef<HTMLDivElement>(null);
  const close = useRef(onClose); close.current = onClose;
  const id = useId();
  useEffect(() => {
    const before = document.activeElement as HTMLElement | null;
    const focusable = () => Array.from(box.current?.querySelectorAll<HTMLElement>("input,select,textarea,button,a[href],[tabindex]:not([tabindex='-1'])") ?? [])
      .filter((el) => !(el as HTMLButtonElement).disabled && el.offsetParent !== null);
    if (!box.current?.contains(document.activeElement)) (focusable().find((el) => !el.classList.contains("modal-x")) ?? box.current)?.focus();
    const key = (e: KeyboardEvent) => {
      if (e.key === "Escape") { e.preventDefault(); close.current(); return; }
      if (e.key !== "Tab") return;
      const els = focusable(); if (els.length === 0) return;
      const first = els[0], last = els[els.length - 1];
      if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
      else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
    };
    document.addEventListener("keydown", key);
    document.body.classList.add("modal-open");
    return () => { document.removeEventListener("keydown", key); document.body.classList.remove("modal-open"); before?.focus?.(); };
  }, []);
  return (
    <div className="modal-back" onMouseDown={(e) => { if (closeOnBackdrop && e.target === e.currentTarget) close.current(); }}>
      <div ref={box} className={"modal" + (wide ? " wide" : "")} role="dialog" aria-modal="true" aria-labelledby={id} tabIndex={-1}>
        <div className="modal-head"><h3 id={id}>{title}</h3><button className="modal-x" aria-label="Close" onClick={() => close.current()}>×</button></div>
        <div className="modal-body">{children}</div>
        {footer && <div className="modal-foot">{footer}</div>}
      </div>
    </div>
  );
}
