// Keeps one answer fresh: at most one request at a time and one queued behind it, older answers dropped, and no more requests once
// the sign-in is refused.

export type Fresh<T> = { data: T | null; error: unknown; loadedAt: number | null; stopped: boolean };

export function createRefresher<T>(load: () => Promise<T>, publish: (state: Fresh<T>) => void, now: () => number = Date.now) {
  let state: Fresh<T> = { data: null, error: null, loadedAt: null, stopped: false };
  let running = false, queued = false, closed = false;
  const set = (next: Partial<Fresh<T>>) => { state = { ...state, ...next }; if (!closed) publish(state); };

  async function request(): Promise<void> {
    if (closed || state.stopped) return;
    if (running) { queued = true; return; }
    running = true;
    do {
      queued = false;
      try { set({ data: await load(), error: null, loadedAt: now() }); }
      catch (error) {
        const status = (error as { status?: number }).status;
        // A refused sign-in also removes what was shown: it may no longer be theirs to see.
        if (status === 401 || status === 403) set({ data: null, error, stopped: true });
        else set({ error });
      }
    } while (queued && !closed && !state.stopped);
    running = false;
  }

  return { request, close: () => { closed = true; } };
}

/** An answer is out of date when the last request failed or nothing has succeeded for this long. */
export const STALE_MS = 30_000;
export const isStale = (s: Fresh<unknown>, now: number) => s.loadedAt != null && (s.error != null || now - s.loadedAt > STALE_MS);
