import { useEffect, useRef, useState } from "react";
import { createRefresher, type Fresh } from "./refresher";

const empty = { data: null, error: null, loadedAt: null, stopped: false };

/** Loads `key`'s answer, again when `signal` changes, every 15 s while the page is visible, and when it becomes visible. */
export function useFresh<T>(key: string, load: () => Promise<T>, signal: unknown): Fresh<T> & { reload: () => void } {
  const [held, setHeld] = useState<{ key: string; state: Fresh<T> }>({ key, state: empty });
  const loader = useRef(load); loader.current = load;
  const current = useRef<ReturnType<typeof createRefresher<T>> | null>(null);
  useEffect(() => {
    // A new refresher per key: an answer to the previous key is never published.
    const r = createRefresher<T>(() => loader.current(), (state) => setHeld({ key, state }));
    current.current = r;
    void r.request();
    const visible = () => { if (document.visibilityState === "visible") void r.request(); };
    const timer = setInterval(visible, 15_000);
    document.addEventListener("visibilitychange", visible);
    window.addEventListener("online", visible);
    return () => { r.close(); clearInterval(timer); document.removeEventListener("visibilitychange", visible); window.removeEventListener("online", visible); };
  }, [key]);
  useEffect(() => { void current.current?.request(); }, [signal]);
  const state: Fresh<T> = held.key === key ? held.state : empty;
  return { ...state, reload: () => void current.current?.request() };
}
