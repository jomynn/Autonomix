import { useEffect, useState } from "react";
import { connectEvents, get, getToken, setToken } from "./api";
import { Err } from "./ui";
import { TopBar } from "./TopBar";
import { Dashboard } from "./pages/Dashboard";
import { Agents } from "./pages/Agents";
import { Monitor } from "./pages/Monitor";
import { NexoraMap } from "./pages/NexoraMap";
import { Schedules } from "./pages/Schedules";
import { McpServers } from "./pages/McpServers";
import { Wiki } from "./pages/Wiki";
import { McpGateway } from "./pages/McpGateway";
import { Teams } from "./pages/Teams";
import { Chat } from "./pages/Chat";
import { Developer } from "./pages/Developer";
import { Approvals } from "./pages/Approvals";
import { Evidence } from "./pages/Evidence";
import { Audit } from "./pages/Audit";
import { Settings } from "./pages/Settings";
import { Access } from "./pages/Access";
import { Kickoff } from "./pages/Kickoff";
import { Tour } from "./Tour";

import { ConnDot, type Conn } from "./motion";
import { href, linkClick, navigate, useRoute, type Page } from "./router";

const GROUPS: { title: string; items: Page[] }[] = [
  { title: "Operations", items: ["Dashboard", "Monitor", "NEXORA Map"] },
  { title: "Build", items: ["Agents", "Teams", "Schedules", "MCP servers", "MCP gateway", "Agent wiki"] },
  { title: "Work", items: ["Chat", "Developer", "Kickoff"] },
  { title: "Governance", items: ["Approvals", "Evidence", "Audit", "Access"] },
];

/* 18px line icons, drawn with currentColor so they follow the active/hover state. */
const ICON: Record<string, string> = {
  Dashboard: "M3 3h7v9H3zM14 3h7v5h-7zM14 12h7v9h-7zM3 16h7v5H3z",
  Monitor: "M3 12h4l3-8 4 16 3-8h4",
  "NEXORA Map": "M9 4L3 6v14l6-2 6 2 6-2V4l-6 2zM9 4v14M15 6v14",
  Agents: "M12 4a4 4 0 100 8 4 4 0 000-8zM4 21c0-4 3.6-6 8-6s8 2 8 6",
  Teams: "M8 8a3 3 0 100-6 3 3 0 000 6zM16 10a3 3 0 100-6 3 3 0 000 6zM2 20c0-3 2.7-5 6-5s6 2 6 5M14 15c3 0 8 .5 8 5",
  Schedules: "M4 6h16v14H4zM4 10h16M8 3v4M16 3v4",
  "MCP servers": "M9 3v5M15 3v5M6 8h12v3a6 6 0 01-12 0zM12 17v4",
  "MCP gateway": "M3 12h6M15 12h6M9 7l3 5-3 5M15 7l-3 5 3 5",
  "Agent wiki": "M4 4h7a2 2 0 012 2v14a2 2 0 00-2-2H4zM20 4h-7a2 2 0 00-2 2v14a2 2 0 012-2h7z",
  Chat: "M4 5h16v11H9l-5 4z",
  Developer: "M9 7l-5 5 5 5M15 7l5 5-5 5",
  Kickoff: "M6 3h9l4 4v14H6zM14 3v5h5M9 14l2 2 4-4",
  Approvals: "M5 12l4 4 10-10",
  Evidence: "M6 3h9l4 4v14H6zM14 3v5h5M9 13h7M9 17h7",
  Audit: "M11 4a7 7 0 100 14 7 7 0 000-14zM16 16l5 5M8 11l2 2 4-4",
  Access: "M14 7a4 4 0 11-4 4M10 11l-7 7v3h3l1-1v-2h2v-2h2l1-1",
  Settings: "M12 9a3 3 0 100 6 3 3 0 000-6zM19 12l2-1-2-4-2 1-2-1-1-2h-4l-1 2-2 1-2-1-2 4 2 1v2l-2 1 2 4 2-1 2 1 1 2h4l1-2 2-1 2 1 2-4-2-1z",
  "Sign out": "M10 4H5v16h5M15 8l4 4-4 4M19 12H9",
  Menu: "M4 7h16M4 12h16M4 17h16",
};
function Icon({ name }: { name: string }) {
  return <svg className="ico" viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d={ICON[name]} /></svg>;
}

export type Live = { tick: number; deltas: Record<string, string>; last?: { name: string; payload: any } };

export function App() {
  const [authed, setAuthed] = useState(!!getToken());
  if (!authed) return <Login onDone={() => setAuthed(true)} />;
  return <Shell onSignOut={() => { setToken(""); setAuthed(false); }} />;
}

function Login({ onDone }: { onDone: () => void }) {
  const [t, setT] = useState("");
  const [err, setErr] = useState<unknown>(null);
  const go = async () => {
    if (t.trim().startsWith("amx_pat_")) { setErr(new Error("That is an access token, which is for scripts and tools. Sign in here with the Owner token.")); return; }
    setToken(t);
    try { await get("/agents"); onDone(); } catch (e) { setToken(""); setErr(e); }
  };
  return (
    <div className="login card">
      <h2>Autonomix</h2>
      <p className="dim">Paste the Owner token. It stays in this tab only and is never put in a URL.</p>
      <ul className="dim" style={{ paddingLeft: 18, margin: "8px 0 12px" }}>
        <li>Started with <code>scripts/run.sh</code> on a Mac: it is already on your clipboard, so press Cmd+V.</li>
        <li>Otherwise it is the file <code>owner-token</code> in the data folder (default <code>data/owner-token</code>). Show it with <code>cat data/owner-token</code>.</li>
        <li>The script prints the exact path when it starts.</li>
      </ul>
      <Err e={err} />
      <input className="wide mono" type="password" value={t} onChange={(e) => setT(e.target.value)} onKeyDown={(e) => e.key === "Enter" && go()} autoFocus />
      <div className="gap"><button className="btn" onClick={go} disabled={!t.trim()}>Sign in</button></div>
    </div>
  );
}

function Shell({ onSignOut }: { onSignOut: () => void }) {
  const route = useRoute();
  const page = route.page;
  useEffect(() => { document.title = (page ?? "Not found") + " · Autonomix"; }, [page]);
  const [live, setLive] = useState<Live>({ tick: 0, deltas: {} });
  const [pending, setPending] = useState(0);
  const [conn, setConn] = useState<Conn>("reconnecting");
  // Collapsed sidebar (icons only), remembered in this browser.
  const [mini, setMini] = useState(() => localStorage.getItem("autonomix.sidebar") === "mini");
  const toggleMini = () => setMini((m) => { localStorage.setItem("autonomix.sidebar", m ? "full" : "mini"); return !m; });
  // Product tour: first visit, the Tour button, or ?tour=1 (add &autoplay=1 for hands-free playback).
  const qs = new URLSearchParams(window.location.search);
  const [tour, setTour] = useState(() => qs.get("tour") === "1" || localStorage.getItem("autonomix.tour") !== "done");
  const [autoplay] = useState(() => qs.get("autoplay") === "1");
  const endTour = () => { localStorage.setItem("autonomix.tour", "done"); setTour(false); if (window.location.search) navigate(window.location.pathname, { replace: true }); };
  const group = GROUPS.find((g) => page && g.items.includes(page))?.title;

  useEffect(() => {
    const stop = connectEvents((name, payload) =>
      setLive((l) => ({
        tick: l.tick + 1,
        last: { name, payload },
        deltas: name === "delta" ? { ...l.deltas, [payload.taskId]: (l.deltas[payload.taskId] ?? "") + payload.text } : l.deltas,
      })), setConn);
    return stop;
  }, []);

  useEffect(() => {
    const refresh = () => get("/approvals?status=Pending").then((a) => setPending(a.length), () => undefined);
    void refresh();
    const id = setInterval(refresh, 5000);
    return () => clearInterval(id);
  }, [live.tick]);

  return (
    <div className={"shell" + (mini ? " mini" : "")}>
      <aside className="sidebar">
        <a className="brand" href={href("Dashboard")} onClick={linkClick(href("Dashboard"))}><span className="logo" aria-hidden>A</span><span className="brand-name">Autonomix</span></a>
        <nav aria-label="Sections">
          {GROUPS.map((g) => (
            <div className="navgroup" key={g.title}>
              <div className="nav-title">{g.title}</div>
              {g.items.map((p) => (
                <a key={p} href={href(p)} title={mini ? p : undefined} className={"navlink" + (p === page ? " on" : "")} aria-current={p === page ? "page" : undefined} onClick={linkClick(href(p))}>
                  <Icon name={p} /><span className="navlabel">{p}</span>
                  {p === "Approvals" && pending > 0 && <span className="badge" title={`${pending} waiting for you`}>{pending}</span>}
                </a>
              ))}
            </div>
          ))}
          <div className="navgroup nav-end">
            <a href={href("Settings")} title={mini ? "Settings" : undefined} className={"navlink" + (page === "Settings" ? " on" : "")} aria-current={page === "Settings" ? "page" : undefined} onClick={linkClick(href("Settings"))}><Icon name="Settings" /><span className="navlabel">Settings</span></a>
            <button className="navlink" title={mini ? "Sign out" : undefined} onClick={onSignOut}><Icon name="Sign out" /><span className="navlabel">Sign out</span></button>
          </div>
        </nav>
      </aside>
      <div className="frame">
        <header className="topbar">
          <button className="burger" onClick={toggleMini} aria-label={mini ? "Expand the sidebar" : "Collapse the sidebar"} aria-pressed={mini}><Icon name="Menu" /></button>
          <ConnDot state={conn} />
          <TopBar pending={pending} onTour={() => setTour(true)}
            onBell={() => navigate(href("Approvals"))}
            onNew={() => navigate(href("Developer", ["new"]))}
            onOpen={(h) => navigate(
              h.kind === "Work item" ? href("Developer", [h.id]) : h.kind === "Agent" ? href("Agents", [h.id])
              : h.kind === "Team" ? href("Teams", [h.id]) : href("Evidence", [], { task: h.id }))} />
        </header>
        <main>
        <div className="page" key={page ?? "404"}>
          {page && page !== "Dashboard" && (
            <div className="crumbs" role="navigation" aria-label="Breadcrumb">
              <a href={href("Dashboard")} onClick={linkClick(href("Dashboard"))}>Home</a>
              {group && <><span aria-hidden>›</span><span>{group}</span></>}
              <span aria-hidden>›</span><span aria-current="page">{page}</span>
            </div>
          )}
        {page === null && <NotFound path={route.path} />}
        {page === "Dashboard" && <Dashboard live={live} route={route} go={(p) => navigate(p.startsWith("/") ? p : href(p as Page))} />}
        {page === "Monitor" && <Monitor live={live} />}
        {page === "NEXORA Map" && <NexoraMap live={live} route={route} />}
        {page === "Agents" && <Agents route={route} />}
        {page === "Teams" && <Teams route={route} />}
        {page === "Schedules" && <Schedules />}
        {page === "MCP servers" && <McpServers />}
        {page === "MCP gateway" && <McpGateway />}
        {page === "Agent wiki" && <Wiki />}
        {page === "Chat" && <Chat live={live} route={route} />}
        {page === "Developer" && <Developer live={live} route={route} />}
        {page === "Kickoff" && <Kickoff live={live} route={route} />}
        {page === "Approvals" && <Approvals live={live} />}
        {page === "Evidence" && <Evidence live={live} route={route} />}
        {page === "Audit" && <Audit live={live} route={route} />}
        {page === "Access" && <Access />}
        {page === "Settings" && <Settings />}
        </div>
        </main>
      </div>
      {tour && <Tour onClose={endTour} autoplay={autoplay} />}
    </div>
  );
}

function NotFound({ path }: { path: string }) {
  return (
    <div className="card">
      <h2 style={{ marginTop: 0 }}>Page not found</h2>
      <div className="dim">There is no page at <code>{path}</code>.</div>
      <div className="gap"><a href={href("Dashboard")} onClick={linkClick(href("Dashboard"))} className="btn" style={{ textDecoration: "none", display: "inline-block" }}>Go to the Dashboard</a></div>
    </div>
  );
}
