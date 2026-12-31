import { useEffect, useRef, useState } from "react";
import { flushSync } from "react-dom";

/**
 * A small router on the History API. Every page has a path ("/developer"), an optional sub-path ("/developer/<id>")
 * and query parameters ("/dashboard?period=7d"). Back/forward work, links can be bookmarked or opened in a new tab.
 * The Owner token is never part of a URL: a new tab asks for it and then opens the requested address.
 */
export const PAGES = ["Dashboard", "Monitor", "NEXORA Map", "Agents", "Teams", "Schedules", "MCP servers", "MCP gateway", "Agent wiki", "Chat", "Developer", "Kickoff", "Approvals", "Evidence", "Audit", "Access", "Settings"] as const;
export type Page = (typeof PAGES)[number];

export type Route = { page: Page | null; sub: string[]; query: URLSearchParams; path: string };

const slug = (p: Page) => p.toLowerCase().replace(/ /g, "-");
const EVENT = "autonomix:navigate";

export function parse(loc: Location = window.location): Route {
  const parts = loc.pathname.split("/").filter(Boolean).map((x) => { try { return decodeURIComponent(x); } catch { return x; } });
  const first = (parts[0] ?? "dashboard").toLowerCase();
  const page = PAGES.find((p) => slug(p) === first) ?? null;
  return { page, sub: parts.slice(1), query: new URLSearchParams(loc.search), path: loc.pathname + loc.search };
}

/** Builds "/page/sub?query". Empty query values are dropped. */
export function href(page: Page, sub: (string | null | undefined)[] = [], query: Record<string, string | null | undefined> = {}): string {
  const path = "/" + [slug(page), ...sub.filter((s): s is string => !!s).map(encodeURIComponent)].join("/");
  const q = new URLSearchParams();
  for (const [k, v] of Object.entries(query)) if (v != null && v !== "") q.set(k, v);
  const s = q.toString();
  return path + (s ? "?" + s : "");
}

export function navigate(to: string, opts: { replace?: boolean } = {}) {
  const cur = window.location.pathname + window.location.search;
  if (to === cur) return;
  if (opts.replace) history.replaceState(null, "", to); else history.pushState(null, "", to);
  window.dispatchEvent(new Event(EVENT));
}

/** Changes query parameters of the current address without adding a history entry (for filters and periods). */
export function setQuery(values: Record<string, string | null | undefined>) {
  const q = new URLSearchParams(window.location.search);
  for (const [k, v] of Object.entries(values)) if (v == null || v === "") q.delete(k); else q.set(k, v);
  const s = q.toString();
  navigate(window.location.pathname + (s ? "?" + s : ""), { replace: true });
}

export function useRoute(): Route {
  const [route, setRoute] = useState(() => parse());
  const last = useRef(window.location.pathname);
  useEffect(() => {
    // A change of page morphs the page heading into the next one (View Transitions API); filters and sub-paths on the same page just update.
    const on = () => {
      const next = parse(), changed = window.location.pathname.split("/")[1] !== last.current.split("/")[1];
      last.current = window.location.pathname;
      const vt = (document as any).startViewTransition?.bind(document);
      const calm = window.matchMedia("(prefers-reduced-motion: reduce)").matches || document.documentElement.dataset.motion === "off";
      if (changed && vt && !calm) vt(() => flushSync(() => setRoute(next))); else setRoute(next);
    };
    window.addEventListener("popstate", on);
    window.addEventListener(EVENT, on);
    return () => { window.removeEventListener("popstate", on); window.removeEventListener(EVENT, on); };
  }, []);
  return route;
}

/** Plain left clicks navigate in place; middle/cmd/ctrl clicks keep the browser's own behaviour (new tab). */
export function linkClick(to: string) {
  return (e: React.MouseEvent) => {
    if (e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
    e.preventDefault();
    navigate(to);
  };
}
