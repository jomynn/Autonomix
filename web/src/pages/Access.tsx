import { useState } from "react";
import { del, get, post, put } from "../api";
import { Err, useAction, useLoad, when } from "../ui";

const SCOPE_TEXT: Record<string, string> = {
  read: "Read dashboards, work items, tasks, evidence and live events",
  "tasks:create": "Start chat tasks, create work items, cancel tasks",
  "work-items:run": "Start, verify and request review of work items",
};

/** Access tokens for scripts and tools, and API keys for model providers. Both are write-only: a secret is never shown twice. */
export function Access() {
  return (
    <>
      <h2>Access &amp; keys</h2>
      <div className="banner">Only you (the Owner token) can open this page. Secrets are shown once and never again. Approvals, Owner decisions, configuration and this page can never be reached with an access token.</div>
      <Tokens />
      <ProviderKeys />
    </>
  );
}

function Tokens() {
  const data = useLoad(() => get("/access-tokens"), []);
  const act = useAction();
  const [name, setName] = useState("");
  const [scopes, setScopes] = useState<string[]>(["read"]);
  const [days, setDays] = useState(30);
  const [fresh, setFresh] = useState<{ name: string; secret: string } | null>(null);
  const [copied, setCopied] = useState(false);
  const d = data.data;
  const active = (d?.tokens ?? []).filter((t: any) => t.status === "active").length;
  const toggle = (s: string) => setScopes((x) => (x.includes(s) ? x.filter((y) => y !== s) : [...x, s]));

  return (
    <>
      <h3>Access tokens</h3>
      <Err e={act.error ?? data.error} />
      {fresh && (
        <div className="card secret-once" role="alert">
          <b>Copy the token for "{fresh.name}" now. It will not be shown again.</b>
          <div className="row gap"><code className="secret grow">{fresh.secret}</code>
            <button className="btn" onClick={async () => { await navigator.clipboard.writeText(fresh.secret); setCopied(true); }}>{copied ? "Copied" : "Copy"}</button>
            <button className="btn ghost" onClick={() => { setFresh(null); setCopied(false); }}>Done</button></div>
          <div className="dim gap">Use it as <code>Authorization: Bearer &lt;token&gt;</code> against <code>{location.origin}/api</code>. It only works from this machine.</div>
        </div>
      )}
      <div className="card">
        <div className="row">
          <input className="grow" placeholder="Name, e.g. ci-script" value={name} maxLength={60} onChange={(e) => setName(e.target.value)} />
          <label className="dim">Expires in <select value={days} onChange={(e) => setDays(Number(e.target.value))}>
            {[1, 7, 30, 60, 90].map((n) => <option key={n} value={n}>{n} day{n > 1 ? "s" : ""}</option>)}</select></label>
        </div>
        <div className="scopes gap">
          {(d?.scopes ?? []).map((s: string) => (
            <label key={s} className={"scope" + (scopes.includes(s) ? " on" : "")}>
              <input type="checkbox" checked={scopes.includes(s)} onChange={() => toggle(s)} />
              <span><b className="mono">{s}</b><span className="dim">{SCOPE_TEXT[s] ?? ""}</span></span>
            </label>
          ))}
        </div>
        <div className="row gap"><span className="dim grow">{active} of {d?.maxActive ?? 10} active tokens</span>
          <button className="btn" disabled={act.busy || !name.trim() || scopes.length === 0} onClick={() => act.run(async () => {
            const r = await post("/access-tokens", { name, scopes, expiresInDays: days });
            setFresh({ name: r.token.name, secret: r.secret }); setCopied(false); setName(""); await data.reload();
          })}>Create token</button></div>
      </div>
      {(d?.tokens ?? []).length === 0 ? <div className="dim">No access tokens yet.</div> : (
        <table>
          <thead><tr><th>Name</th><th>Token</th><th>Scopes</th><th>Created</th><th>Expires</th><th>Last used</th><th>Status</th><th /></tr></thead>
          <tbody>{d.tokens.map((t: any) => (
            <tr key={t.id} className={t.status !== "active" ? "faded" : ""}>
              <td>{t.name}</td><td className="mono dim">{t.prefix}…</td>
              <td>{t.scopes.map((s: string) => <span key={s} className="pill">{s}</span>)}</td>
              <td className="dim">{when(t.createdAt)}</td><td className="dim">{when(t.expiresAt)}</td><td className="dim">{t.lastUsedAt ? when(t.lastUsedAt) : "never"}</td>
              <td><span className={"pill " + (t.status === "active" ? "ok" : "bad")}>{t.status}</span></td>
              <td>{t.status === "active" && <button className="btn ghost" disabled={act.busy} onClick={() => {
                if (confirm(`Revoke "${t.name}"? Scripts using it stop working at once.`)) act.run(async () => { await del("/access-tokens/" + t.id); await data.reload(); });
              }}>Revoke</button>}</td>
            </tr>))}</tbody>
        </table>
      )}
    </>
  );
}

function ProviderKeys() {
  const data = useLoad(() => get("/provider-keys"), []);
  const act = useAction();
  const [editing, setEditing] = useState<string | null>(null);
  const [value, setValue] = useState("");
  const rows: any[] = data.data ?? [];
  return (
    <>
      <h3>Provider API keys</h3>
      <Err e={act.error ?? data.error} />
      <div className="dim" style={{ marginBottom: 8 }}>Keys are stored encrypted in the data folder (<code>provider-keys.json</code>, with the encryption key in <code>secrets.key</code>). Anyone who can read the whole data folder as your user can decrypt them. An environment variable, when set, is used instead. A key never turns cloud use on: that stays with the cloud setting.</div>
      {rows.length === 0 ? <div className="card dim">No provider here needs a key. Cloud providers and providers with an API key variable appear here once they are configured (see docs/09-CONFIGURATION.md).</div> : (
        <table>
          <thead><tr><th>Provider</th><th>Kind</th><th>Key in use</th><th>Stored key</th><th>Updated</th><th /></tr></thead>
          <tbody>{rows.map((r) => (
            <tr key={r.provider}>
              <td><b>{r.provider}</b>{r.cloud && <span className="pill warn" style={{ marginLeft: 6 }}>cloud</span>}{!r.enabled && <span className="pill" style={{ marginLeft: 6 }}>disabled</span>}</td>
              <td className="dim">{r.kind}</td>
              <td>{r.source === "environment" ? <span className="pill ok">● env {r.apiKeyEnv}</span> : r.source === "stored" ? <span className="pill ok">● stored</span> : <span className="pill bad">✖ none</span>}</td>
              <td className="mono">{r.stored ? (r.hint ?? "set") : <span className="dim">—</span>}</td>
              <td className="dim">{r.updatedAt ? when(r.updatedAt) : "—"}</td>
              <td>{editing === r.provider ? (
                <div className="row">
                  <input type="password" autoComplete="off" className="mono" placeholder="paste the key" value={value} onChange={(e) => setValue(e.target.value)} autoFocus />
                  <button className="btn" disabled={act.busy || value.trim().length < 8} onClick={() => act.run(async () => { await put("/provider-keys/" + r.provider, { key: value }); setValue(""); setEditing(null); await data.reload(); })}>Save</button>
                  <button className="btn ghost" onClick={() => { setValue(""); setEditing(null); }}>Cancel</button>
                </div>
              ) : (
                <div className="row">
                  <button className="btn ghost" onClick={() => { setEditing(r.provider); setValue(""); }}>{r.stored ? "Replace" : "Add key"}</button>
                  {r.stored && <button className="btn ghost" disabled={act.busy} onClick={() => {
                    if (confirm(`Remove the stored key for ${r.provider}?`)) act.run(async () => { await del("/provider-keys/" + r.provider); await data.reload(); });
                  }}>Remove</button>}
                </div>)}
              </td>
            </tr>))}</tbody>
        </table>
      )}
      {rows.some((r) => r.source === "environment" && r.stored) && <div className="dim gap">A provider with its environment variable set uses that variable; its stored key is kept but not used.</div>}
    </>
  );
}
