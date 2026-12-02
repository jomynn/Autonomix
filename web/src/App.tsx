import { useEffect, useState } from "react";
import { connectEvents, get, getToken, setToken } from "./api";
import { Err } from "./ui";
import { TopBar } from "./TopBar";
import { Dashboard } from "./pages/Dashboard";
import { Agents } from "./pages/Agents";
import { Monitor } from "./pages/Monitor";
import { Schedules } from "./pages/Schedules";
import { Teams } from "./pages/Teams";
import { Chat } from "./pages/Chat";
import { Developer } from "./pages/Developer";
import { Approvals } from "./pages/Approvals";
import { Evidence } from "./pages/Evidence";
import { Settings } from "./pages/Settings";
import { Access } from "./pages/Access";

const pages = ["Dashboard", "Monitor", "Agents", "Teams", "Schedules", "Chat", "Developer", "Approvals", "Evidence", "Access", "Settings"] as const;
type Page = (typeof pages)[number];

const GROUPS: { title: string; items: Page[] }[] = [
  { title: "Operations", items: ["Dashboard", "Monitor"] },
  { title: "Build", items: ["Agents", "Teams", "Schedules"] },
  { title: "Work", items: ["Chat", "Developer"] },
  { title: "Governance", items: ["Approvals", "Evidence", "Access"] },
];

/* 18px line icons, drawn with currentColor so they follow the active/hover state. */
const ICON: Record<string, string> = {
  Dashboard: "M3 3h7v9H3zM14 3h7v5h-7zM14 12h7v9h-7zM3 16h7v5H3z",
  Monitor: "M3 12h4l3-8 4 16 3-8h4",
  Agents: "M12 4a4 4 0 100 8 4 4 0 000-8zM4 21c0-4 3.6-6 8-6s8 2 8 6",
  Teams: "M8 8a3 3 0 100-6 3 3 0 000 6zM16 10a3 3 0 100-6 3 3 0 000 6zM2 20c0-3 2.7-5 6-5s6 2 6 5M14 15c3 0 8 .5 8 5",
  Schedules: "M4 6h16v14H4zM4 10h16M8 3v4M16 3v4",
  Chat: "M4 5h16v11H9l-5 4z",
  Developer: "M9 7l-5 5 5 5M15 7l5 5-5 5",
  Approvals: "M5 12l4 4 10-10",
  Evidence: "M6 3h9l4 4v14H6zM14 3v5h5M9 13h7M9 17h7",
  Access: "M14 7a4 4 0 11-4 4M10 11l-7 7v3h3l1-1v-2h2v-2h2l1-1",
  Settings: "M12 9a3 3 0 100 6 3 3 0 000-6zM19 12l2-1-2-4-2 1-2-1-1-2h-4l-1 2-2 1-2-1-2 4 2 1v2l-2 1 2 4 2-1 2 1 1 2h4l1-2 2-1 2 1 2-4-2-1z",
  "Sign out": "M10 4H5v16h5M15 8l4 4-4 4M19 12H9",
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
  const [page, setPage] = useState<Page>("Dashboard");
  const [live, setLive] = useState<Live>({ tick: 0, deltas: {} });
  const [pending, setPending] = useState(0);
  const [intent, setIntent] = useState<{ openId?: string; compose?: boolean; n: number }>({ n: 0 });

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
      <nav>
        <div className="brand"><span className="logo" aria-hidden>A</span><h1>Autonomix</h1></div>
        {GROUPS.map((g) => (
          <div className="navgroup" key={g.title}>
            <div className="navtitle">{g.title}</div>
            {g.items.map((p) => (
              <button key={p} className={p === page ? "on" : ""} aria-current={p === page ? "page" : undefined} onClick={() => setPage(p)}>
                <Icon name={p} /><span>{p}</span>
                {p === "Approvals" && pending > 0 && <span className="badge" title={`${pending} waiting for you`}>{pending}</span>}
              </button>
            ))}
          </div>
        ))}
        <div style={{ flex: 1 }} />
        <div className="navgroup">
          <button className={page === "Settings" ? "on" : ""} aria-current={page === "Settings" ? "page" : undefined} onClick={() => setPage("Settings")}><Icon name="Settings" /><span>Settings</span></button>
          <button onClick={onSignOut}><Icon name="Sign out" /><span>Sign out</span></button>
        </div>
      </nav>
      <main>
        <TopBar pending={pending}
          onBell={() => setPage("Approvals")}
          onNew={() => { setPage("Developer"); setIntent((i) => ({ compose: true, n: i.n + 1 })); }}
          onOpen={(h) => { setPage(h.page as Page); if (h.kind === "Work item") setIntent((i) => ({ openId: h.id, n: i.n + 1 })); }} />
        {page === "Dashboard" && <Dashboard live={live} go={(p) => setPage(p as Page)} />}
        {page === "Monitor" && <Monitor live={live} />}
        {page === "Agents" && <Agents />}
        {page === "Teams" && <Teams />}
        {page === "Schedules" && <Schedules />}
        {page === "Chat" && <Chat live={live} />}
        {page === "Developer" && <Developer live={live} intent={intent} />}
        {page === "Approvals" && <Approvals live={live} />}
        {page === "Evidence" && <Evidence live={live} />}
        {page === "Access" && <Access />}
        {page === "Settings" && <Settings />}
      </main>
    </div>
  );
}
