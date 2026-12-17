import * as signalR from "@microsoft/signalr";

// The Owner token lives in sessionStorage only: it is typed in by the Owner, never embedded in the page, and gone when the tab closes.
const KEY = "autonomix.owner-token";
export const getToken = () => sessionStorage.getItem(KEY) ?? "";
export const setToken = (t: string) => (t ? sessionStorage.setItem(KEY, t.trim()) : sessionStorage.removeItem(KEY));

export class ApiError extends Error {
  /** A machine-readable reason, when the server gives one (for example "provider_keys_damaged"). */
  constructor(public status: number, message: string, public code?: string, public data?: any) { super(message); }
}

export async function api<T = any>(method: string, path: string, body?: unknown): Promise<T> {
  const res = await fetch("/api" + path, {
    method,
    headers: { Authorization: "Bearer " + getToken(), ...(body !== undefined ? { "Content-Type": "application/json" } : {}) },
    body: body !== undefined ? JSON.stringify(body) : undefined,
  });
  const text = await res.text();
  const data = text ? JSON.parse(text) : null;
  if (!res.ok) throw new ApiError(res.status, data?.error ?? res.statusText, data?.code ?? undefined, data);
  return data as T;
}

export const get = <T = any>(p: string) => api<T>("GET", p);
export const post = <T = any>(p: string, b?: unknown) => api<T>("POST", p, b ?? {});
export const del = <T = any>(p: string) => api<T>("DELETE", p);
export const put = <T = any>(p: string, b: unknown) => api<T>("PUT", p, b);

export type EventHandler = (name: string, payload: any) => void;
const names = ["task", "workitem", "approval", "tool", "delta", "evidence", "docreview"];

export function connectEvents(onEvent: EventHandler, onState?: (s: "live" | "reconnecting" | "offline") => void): () => void {
  const conn = new signalR.HubConnectionBuilder()
    .withUrl("/hub", { accessTokenFactory: () => getToken() })
    .withAutomaticReconnect()
    .build();
  for (const n of names) conn.on(n, (p) => onEvent(n, p));
  conn.onreconnecting(() => onState?.("reconnecting"));
  conn.onreconnected(() => onState?.("live"));
  conn.onclose(() => onState?.("offline"));
  conn.start().then(() => onState?.("live"), () => onState?.("offline"));
  return () => { void conn.stop(); };
}
