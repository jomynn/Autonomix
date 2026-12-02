import { useState } from "react";
import { ApiError, del, get, post, put } from "../api";
import { Err, Pill, useAction, useLoad, when } from "../ui";

type Pin = { id: string; toolName: string; remoteName: string; description: string; risk: Risk; autoAllow: boolean };
type Server = {
  id: string; name: string; description: string; transport: string; image: string; command: string[]; envNames: string[];
  memoryMb: number; cpus: number; callTimeoutSeconds: number; maxResultChars: number;
  status: "Pending" | "Approved" | "Drifted" | "Disabled"; statusReason?: string | null;
  imageId?: string | null; manifestSha?: string | null; approvedAt?: string | null; createdAt: string; tools: Pin[];
};
type ProbeTool = { remoteName: string; toolName: string; description: string; schema: unknown };
type Probe = { imageId: string; manifestSha: string; tools: ProbeTool[] };
type Risk = "Read" | "Write" | "External";

const short = (s?: string | null, n = 12) => (s ? s.replace(/^sha256:/, "").slice(0, n) : "—");

const blank = { name: "", description: "", image: "", command: "", env: "", memoryMb: 256, cpus: 0.5, callTimeoutSeconds: 30, maxResultChars: 12000 };

/** One argument per line, so arguments with spaces need no quoting. */
const lines = (s: string) => s.split("\n").map((l) => l.trim()).filter(Boolean);

function parseEnv(s: string): Record<string, string> {
  const env: Record<string, string> = {};
  for (const l of lines(s)) {
    const i = l.indexOf("=");
    if (i <= 0) throw new Error(`environment line "${l}" is not NAME=value`);
    env[l.slice(0, i).trim()] = l.slice(i + 1);
  }
  return env;
}

export function McpServers() {
  const list = useLoad<Server[]>(() => get("/mcp/servers"), []);
  const [probes, setProbes] = useState<Record<string, Probe>>({});
  const [d, setD] = useState(blank);
  const [more, setMore] = useState(false);
  const act = useAction();

  const off = list.error instanceof ApiError && list.error.status === 400 && /turned off/i.test(list.error.message);

  const probe = (s: Server) => act.run(async () => {
    const p = await post<Probe>(`/mcp/servers/${s.id}/probe`);
    setProbes((x) => ({ ...x, [s.id]: p }));
  });
  const closeProbe = (id: string) => setProbes((x) => { const y = { ...x }; delete y[id]; return y; });
  const approve = (s: Server, p: Probe) => act.run(async () => {
    await post(`/mcp/servers/${s.id}/approve`, { manifestSha: p.manifestSha, imageId: p.imageId });
    closeProbe(s.id); list.reload();
  });
  const disable = (s: Server) => act.run(async () => { await post(`/mcp/servers/${s.id}/disable`); list.reload(); });
  const remove = (s: Server) => {
    if (!confirm(`Delete MCP server "${s.name}"? Agents that hold its tools keep the grant, but the tools stop existing.`)) return;
    void act.run(async () => { await del(`/mcp/servers/${s.id}`); closeProbe(s.id); list.reload(); });
  };
  const setTool = (t: Pin, risk: Risk, autoAllow: boolean) =>
    act.run(async () => { await put(`/mcp/tools/${t.id}`, { risk, autoAllow: risk === "Read" && autoAllow }); list.reload(); });
  const create = () => act.run(async () => {
    await post("/mcp/servers", {
      name: d.name.trim(), description: d.description.trim() || null, image: d.image.trim(), command: lines(d.command), env: parseEnv(d.env),
      memoryMb: Number(d.memoryMb), cpus: Number(d.cpus), callTimeoutSeconds: Number(d.callTimeoutSeconds), maxResultChars: Number(d.maxResultChars),
    });
    setD(blank); setMore(false); list.reload();
  });

  return (
    <>
      <h2>MCP servers</h2>
      <div className="banner">
        Tools from MCP servers, for your agents. A server runs as a local container with no network and nothing of this machine mounted.
        Nothing is visible to agents until you <b>review</b> its tool list and <b>approve</b> that exact list. If the tool list or image changes later,
        the server turns itself off until you approve again. Every call waits for you in Approvals unless you mark a tool <i>Read</i> and allow it to run on its own.
      </div>

      {off ? (
        <div className="card">
          <b>MCP is turned off.</b>
          <p className="dim">Only you can turn it on, in configuration. Set this in <code>appsettings.json</code> and restart:</p>
          <pre>{`{ "Autonomix": { "Mcp": { "Enabled": true } } }`}</pre>
          <p className="dim">or start with the environment variable <code>Autonomix__Mcp__Enabled=true</code>. See <code>docs/12-MCP.md</code>.</p>
        </div>
      ) : (
        <>
          <Err e={list.error ?? act.error} />
          {(list.data ?? []).map((s) => (
            <div className="card" key={s.id}>
              <div className="row">
                <b>{s.name}</b> <Pill v={s.status} />
                {s.description && <span className="dim">{s.description}</span>}
                <span className="grow" />
                <span className="dim">{s.status === "Approved" ? `approved ${when(s.approvedAt)}` : `added ${when(s.createdAt)}`}</span>
              </div>
              {s.statusReason && <div className={s.status === "Drifted" ? "err" : "dim"}>{s.statusReason}</div>}
              <div className="mono gap">{s.image} {s.command.join(" ")}</div>
              <div className="dim">
                {s.envNames.length > 0 ? `env ${s.envNames.join(", ")} · ` : ""}
                {s.memoryMb} MB · {s.cpus} CPU · {s.callTimeoutSeconds}s per call · up to {s.maxResultChars.toLocaleString()} chars
                {s.manifestSha && <> · tool list <span className="mono">{short(s.manifestSha)}</span> · image <span className="mono">{short(s.imageId)}</span></>}
              </div>

              {s.tools.length > 0 && (
                <table className="gap" style={s.status === "Approved" ? undefined : { opacity: 0.55 }} title={s.status === "Approved" ? undefined : "Off: agents cannot use these tools"}>
                  <thead><tr><th>Tool</th><th>What it says it does</th><th>Risk</th><th>Runs without approval</th></tr></thead>
                  <tbody>
                    {s.tools.map((t) => (
                      <tr key={t.id}>
                        <td className="mono">{t.toolName}</td>
                        <td className="dim" title={t.description}>{t.description.length > 160 ? t.description.slice(0, 160) + "…" : t.description || "—"}</td>
                        <td>
                          <select value={t.risk} disabled={act.busy} onChange={(e) => setTool(t, e.target.value as Risk, t.autoAllow)}>
                            <option value="Read">Read</option><option value="Write">Write</option><option value="External">External</option>
                          </select>
                        </td>
                        <td>
                          <label title={t.risk === "Read" ? "" : "Only Read tools can run without approval"}>
                            <input type="checkbox" checked={t.autoAllow} disabled={act.busy || t.risk !== "Read"} onChange={(e) => setTool(t, t.risk, e.target.checked)} />{" "}
                            {t.autoAllow ? "yes" : "no, asks you"}
                          </label>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              )}

              <div className="gap">
                <button className="btn" disabled={act.busy} onClick={() => probe(s)}>
                  {s.status === "Approved" ? "Review tool list" : s.status === "Pending" ? "Review tool list to approve" : "Review again to turn back on"}
                </button>{" "}
                {s.status === "Approved" && <button className="btn ghost" disabled={act.busy} onClick={() => disable(s)}>Disable</button>}{" "}
                <button className="btn ghost" disabled={act.busy} onClick={() => remove(s)}>Delete</button>
              </div>

              {probes[s.id] && <ProbeReview server={s} p={probes[s.id]} busy={act.busy} onApprove={() => approve(s, probes[s.id])} onClose={() => closeProbe(s.id)} />}
            </div>
          ))}
          {list.data?.length === 0 && <div className="dim">No MCP servers yet.</div>}

          <h3>Add a server</h3>
          <div className="card">
            <div className="row">
              <input style={{ width: 240 }} placeholder="name (lowercase, e.g. docs)" value={d.name} onChange={(e) => setD({ ...d, name: e.target.value })} />
              <input className="grow mono" placeholder="local image, e.g. local/docs-mcp:1 (never pulled)" value={d.image} onChange={(e) => setD({ ...d, image: e.target.value })} />
            </div>
            <input className="wide gap" placeholder="description (optional)" value={d.description} onChange={(e) => setD({ ...d, description: e.target.value })} />
            <div className="row gap" style={{ alignItems: "flex-start" }}>
              <textarea className="grow mono" rows={3} placeholder={"command, one argument per line\nnode\nserver.js"} value={d.command} onChange={(e) => setD({ ...d, command: e.target.value })} />
              <textarea className="grow mono" rows={3} placeholder={"environment, NAME=value per line\nLOG_LEVEL=warn\n(no keys or passwords)"} value={d.env} onChange={(e) => setD({ ...d, env: e.target.value })} />
            </div>
            <div className="gap">
              <button className="btn ghost" onClick={() => setMore(!more)}>{more ? "Hide limits" : "Limits…"}</button>
            </div>
            {more && (
              <div className="row gap">
                <label>memory MB <input type="number" min={64} max={2048} style={{ width: 80 }} value={d.memoryMb} onChange={(e) => setD({ ...d, memoryMb: Number(e.target.value) })} /></label>
                <label>CPUs <input type="number" min={0.1} max={2} step={0.1} style={{ width: 70 }} value={d.cpus} onChange={(e) => setD({ ...d, cpus: Number(e.target.value) })} /></label>
                <label>seconds per call <input type="number" min={1} max={300} style={{ width: 70 }} value={d.callTimeoutSeconds} onChange={(e) => setD({ ...d, callTimeoutSeconds: Number(e.target.value) })} /></label>
                <label>max result chars <input type="number" min={500} max={100000} step={500} style={{ width: 100 }} value={d.maxResultChars} onChange={(e) => setD({ ...d, maxResultChars: Number(e.target.value) })} /></label>
              </div>
            )}
            <div className="gap">
              <button className="btn" disabled={act.busy || !d.name.trim() || !d.image.trim()} onClick={create}>Add (stays off until you approve)</button>
            </div>
          </div>
        </>
      )}
    </>
  );
}

function ProbeReview({ server, p, busy, onApprove, onClose }: { server: Server; p: Probe; busy: boolean; onApprove: () => void; onClose: () => void }) {
  const unchanged = server.manifestSha === p.manifestSha && server.imageId === p.imageId;
  // Compared with what was approved last time, so a changed line stands out instead of having to be spotted.
  const pinned = new Map(server.tools.map((t) => [t.remoteName, t.description]));
  const removed = server.tools.filter((t) => !p.tools.some((x) => x.remoteName === t.remoteName)).map((t) => t.toolName);
  return (
    <div className="callout gap">
      <div className="row">
        <b>Tool list from {server.name}</b>
        <span className="dim">{p.tools.length} tool{p.tools.length === 1 ? "" : "s"} · list <span className="mono">{short(p.manifestSha)}</span> · image <span className="mono">{short(p.imageId)}</span></span>
        {unchanged && server.status === "Approved" && <Pill v="same as approved" />}
      </div>
      <p className="dim">The model reads each description as an instruction. Approve only if every line is something you would let it follow. Agents will see exactly this text.</p>
      {pinned.size > 0 && removed.length > 0 && <div className="dim">No longer offered: <span className="mono">{removed.join(", ")}</span></div>}
      {p.tools.map((t) => (
        <div key={t.toolName} className="gap">
          <div>
            <span className="mono">{t.toolName}</span>{t.remoteName !== t.toolName.split("__").pop() && <span className="dim"> (on the server: {t.remoteName})</span>}
            {pinned.size > 0 && !pinned.has(t.remoteName) && <> <Pill v="new" /></>}
            {pinned.has(t.remoteName) && pinned.get(t.remoteName) !== t.description && <> <span className="pill bad" title={`Approved text: ${pinned.get(t.remoteName)}`}>description changed</span></>}
          </div>
          <pre>{t.description || "(no description)"}</pre>
          <details><summary className="dim">arguments</summary><pre>{JSON.stringify(t.schema, null, 2)}</pre></details>
        </div>
      ))}
      <div className="gap">
        {!(unchanged && server.status === "Approved") && (
          <><button className="btn" disabled={busy} onClick={onApprove}>Approve this exact list</button>{" "}</>
        )}
        <button className="btn" disabled={busy} onClick={onClose}>Close</button>
        {server.status !== "Pending" && !unchanged && <span className="dim"> · approving again turns "runs without approval" off for every tool</span>}
      </div>
    </div>
  );
}
