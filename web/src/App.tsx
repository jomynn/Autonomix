import { useEffect, useState } from "react";
import { connectEvents, get, getToken, setToken } from "./api";
import { Err } from "./ui";
import { TopBar } from "./TopBar";
import { Dashboard } from "./pages/Dashboard";
import { Agents } from "./pages/Agents";
import { Monitor } from "./pages/Monitor";
import { Schedules } from "./pages/Schedules";
import { McpServers } from "./pages/McpServers";
import { Wiki } from "./pages/Wiki";
import { McpGateway } from "./pages/McpGateway";
import { Teams } from "./pages/Teams";
import { Chat } from "./pages/Chat";
import { Developer } from "./pages/Developer";
import { Approvals } from "./pages/Approvals";
import { Evidence } from "./pages/Evidence";
import { Settings } from "./pages/Settings";
import { Access } from "./pages/Access";
import { Kickoff } from "./pages/Kickoff";

import { href, linkClick, navigate, useRoute, type Page } from "./router";

const GROUPS: { title: string; items: Page[] }[] = [
  { title: "Operations", items: ["Dashboard", "Monitor"] },
  { title: "Build", items: ["Agents", "Teams", "Schedules", "MCP servers", "MCP gateway", "Agent wiki"] },
  { title: "Work", items: ["Chat", "Developer", "Kickoff"] },
  { title: "Governance", items: ["Approvals", "Evidence", "Access"] },
];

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

  useEffect(() => {
    const stop = connectEvents((name, payload) =>
      setLive((l) => ({
        tick: l.tick + 1,
        last: { name, payload },
        deltas: name === "delta" ? { ...l.deltas, [payload.taskId]: (l.deltas[payload.taskId] ?? "") + payload.text } : l.deltas,
      })));
    return stop;
  }, []);

  useEffect(() => {
    const refresh = () => get("/approvals?status=Pending").then((a) => setPending(a.length), () => undefined);
    void refresh();
    const id = setInterval(refresh, 5000);
    return () => clearInterval(id);
  }, [live.tick]);

  return (
    <div className="shell">
      <header className="masthead">
        <div className="mast-top">
          <a className="wordmark" href={href("Dashboard")} onClick={linkClick(href("Dashboard"))}>Autonomix</a>
          <span className="mast-sub">Owner&rsquo;s console</span>
          <TopBar pending={pending}
            onBell={() => navigate(href("Approvals"))}
            onNew={() => navigate(href("Developer", ["new"]))}
            onOpen={(h) => navigate(
              h.kind === "Work item" ? href("Developer", [h.id]) : h.kind === "Agent" ? href("Agents", [h.id])
              : h.kind === "Team" ? href("Teams", [h.id]) : href("Evidence", [], { task: h.id }))} />
          <span className="mast-links">
            <a href={href("Settings")} className={"navlink" + (page === "Settings" ? " on" : "")} aria-current={page === "Settings" ? "page" : undefined} onClick={linkClick(href("Settings"))}>Settings</a>
            <button className="navlink" onClick={onSignOut}>Sign out</button>
          </span>
        </div>
        <nav className="sections" aria-label="Sections">
          {GROUPS.map((g) => (
            <div className="sec-group" key={g.title}>
              <span className="sec-title">{g.title}</span>
              {g.items.map((p) => (
                <a key={p} href={href(p)} className={"navlink" + (p === page ? " on" : "")} aria-current={p === page ? "page" : undefined} onClick={linkClick(href(p))}>
                  {p}{p === "Approvals" && pending > 0 && <sup className="badge" title={`${pending} waiting for you`}>{pending}</sup>}
                </a>
              ))}
            </div>
          ))}
        </nav>
      </header>
      <main>
        {page === null && <NotFound path={route.path} />}
        {page === "Dashboard" && <Dashboard live={live} route={route} go={(p) => navigate(p.startsWith("/") ? p : href(p as Page))} />}
        {page === "Monitor" && <Monitor live={live} />}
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
        {page === "Access" && <Access />}
        {page === "Settings" && <Settings />}
      </main>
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
