import { useEffect, useState } from "react";
import { connectEvents, get, getToken, setToken } from "./api";
import { Err } from "./ui";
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

const pages = ["Dashboard", "Monitor", "Agents", "Teams", "Schedules", "Chat", "Developer", "Approvals", "Evidence", "Settings"] as const;
type Page = (typeof pages)[number];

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
        <h1>Autonomix</h1>
        {pages.map((p) => (
          <button key={p} className={p === page ? "on" : ""} onClick={() => setPage(p)}>
            {p}{p === "Approvals" && pending > 0 && <span className="badge">{pending}</span>}
          </button>
        ))}
        <div style={{ flex: 1 }} />
        <button onClick={onSignOut}>Sign out</button>
      </nav>
      <main>
        {page === "Dashboard" && <Dashboard live={live} go={(p) => setPage(p as Page)} />}
        {page === "Monitor" && <Monitor live={live} />}
        {page === "Agents" && <Agents />}
        {page === "Teams" && <Teams />}
        {page === "Schedules" && <Schedules />}
        {page === "Chat" && <Chat live={live} />}
        {page === "Developer" && <Developer live={live} />}
        {page === "Approvals" && <Approvals live={live} />}
        {page === "Evidence" && <Evidence live={live} />}
        {page === "Settings" && <Settings />}
      </main>
    </div>
  );
}
