import { useState } from "react";
import { del, get, post, put } from "../api";
import { toggleScope } from "../scopes";
import { tokenAction } from "../tokenAction";
import { Err, Modal, useAction, useLoad, when } from "../ui";

const SCOPE_TEXT: Record<string, string> = {
  read: "Read dashboards, work items, tasks, evidence and live events",
  "tasks:create": "Start chat tasks, create work items, cancel tasks",
  "work-items:run": "Start, verify, review and audit work items",
  "mcp:invoke": "Call published agents through the MCP gateway (/mcp) only; nothing under /api",
  "audit:read": "For an auditor: read audits and export audit bundles, nothing else. Cannot be combined with another scope",
};

/** Access tokens for scripts and tools, and API keys for model providers. Both are write-only: a secret is never shown twice. */
export function Access() {
  return (
    <>
      <h2>Access &amp; keys</h2>
      <div className="banner">Only you (the Owner token) can open this page. Secrets are shown once and never again. Approvals, Owner decisions, configuration and this page can never be reached with an access token.</div>
      <Tokens />
      <Activity />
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
  const [creating, setCreating] = useState(false);
  const d = data.data;
  const revoke = (t: any) => act.run(async () => {
    const r = await del("/access-tokens/" + t.id);
    await data.reload();
    if (r && r.evidenceRecorded === false) alert(r.warning ?? "The token is revoked, but the evidence record could not be written.");
  });
  const active = (d?.tokens ?? []).filter((t: any) => t.status === "active").length;
  const toggle = (s: string) => setScopes((x) => toggleScope(x, s));

  return (
    <>
      <h3>Access tokens</h3>
      <Err e={(creating ? null : act.error) ?? data.error} />
      {fresh && (
        <Modal title={`Token created: ${fresh.name}`} onClose={() => { setFresh(null); setCopied(false); }} closeOnBackdrop={false}
          footer={<><span className="grow" /><button className="btn" onClick={() => { setFresh(null); setCopied(false); }}>Done</button></>}>
          <div className="callout warn" role="alert"><b>Copy this token now. It will not be shown again.</b></div>
          <div className="row gap"><code className="secret grow">{fresh.secret}</code>
            <button className="btn ghost" onClick={async () => { await navigator.clipboard.writeText(fresh.secret); setCopied(true); }}>{copied ? "Copied" : "Copy"}</button></div>
          <div className="dim gap">Use it as <code>Authorization: Bearer &lt;token&gt;</code> against <code>{location.origin}/api</code>, or <code>{location.origin}/mcp</code> for an <b>mcp:invoke</b> token (for example in a Roblox Studio plugin). It only works from this machine.</div>
        </Modal>
      )}
      <div className="row" style={{ marginBottom: 10 }}><button className="btn" onClick={() => { act.clear(); setCreating(true); }}>New access token</button><span className="dim">{active} of {d?.maxActive ?? 10} active tokens</span></div>
      {creating && (
        <Modal title="New access token" onClose={() => setCreating(false)} closeOnBackdrop={false}
          footer={<><span className="grow" /><button className="btn ghost" onClick={() => setCreating(false)}>Cancel</button>
            <button className="btn" disabled={act.busy || !name.trim() || scopes.length === 0} onClick={() => act.run(async () => {
              const r = await post("/access-tokens", { name, scopes, expiresInDays: days });
              setCreating(false); setFresh({ name: r.token.name, secret: r.secret }); setCopied(false); setName(""); await data.reload();
            })}>Create token</button></>}>
          <Err e={act.error} />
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
        </Modal>
      )}
      {(d?.tokens ?? []).length === 0 ? <div className="dim">No access tokens yet.</div> : (
        <table>
          <thead><tr><th>Name</th><th>Token</th><th>Scopes</th><th>Created</th><th>Expires</th><th>Last used</th><th>Status</th><th /></tr></thead>
          <tbody>{d.tokens.map((t: any) => (
            <tr key={t.id} className={t.status !== "active" ? "faded" : ""}>
              <td>{t.name}</td><td className="mono dim">{t.prefix}…</td>
              <td>{t.scopes.map((s: string) => <span key={s} className="pill">{s}</span>)}</td>
              <td className="dim">{when(t.createdAt)}</td><td className="dim">{when(t.expiresAt)}</td><td className="dim">{t.lastUsedAt ? when(t.lastUsedAt) : "never"}</td>
              <td><span className={"pill " + (t.status === "active" ? "ok" : "bad")}>{t.status}</span></td>
              <td>
                {tokenAction(t) === "revoke" && <button className="btn ghost" disabled={act.busy} onClick={() => {
                  if (confirm(`Revoke "${t.name}"? Scripts using it stop working at once.`)) revoke(t);
                }}>Revoke</button>}
                {tokenAction(t) === "record" && <button className="btn ghost" disabled={act.busy} title="The token is revoked, but its evidence record is missing" onClick={() => revoke(t)}>Write missing record</button>}
              </td>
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
  const rows: any[] = data.data?.keys ?? [];
  const problem: { message: string; code: string | null } | null = data.data?.problem ?? null;
  // The reset is offered strongly only for damaged key files. For a missing secrets.key, restoring it from a backup is the better
  // fix, so that comes first. A problem with no code (permissions, a disk error) is shown with no reset: the files may be healthy.
  const damaged = problem?.code === "provider_keys_damaged";
  const secretMissing = problem?.code === "provider_keys_secret_missing";
  const reset = (strong: boolean) => (
    <button className={"btn " + (strong ? "bad" : "ghost")} disabled={act.busy} onClick={() => {
      if (confirm("Reset stored provider keys? provider-keys.json and secrets.key are moved aside as backups in the data folder, and every stored key has to be entered again. Keys from environment variables are not affected."))
        act.run(async () => { await post("/provider-keys/reset"); await data.reload(); });
    }}>Reset stored keys…</button>
  );
  return (
    <>
      <h3>Provider API keys</h3>
      <Err e={(editing ? null : act.error) ?? data.error} />
      {problem && (
        <div className="card" style={{ marginBottom: 8 }}>
          <div className="bad" style={{ marginBottom: 6 }}>{problem.message}</div>
          {damaged && <div style={{ marginBottom: 6 }}>Resetting moves both key files aside as dated backups in the data folder (nothing is deleted); then enter the keys again.</div>}
          {secretMissing && <div style={{ marginBottom: 6 }}>First, restore <code>secrets.key</code> from a backup of the data folder if you have one: the stored keys then work again as they are. Reset only if you cannot; it moves <code>provider-keys.json</code> aside too, so restoring <code>secrets.key</code> afterwards means renaming both files back by hand.</div>}
          {(damaged || secretMissing) && reset(damaged)}
        </div>
      )}
      {!problem && rows.some((r) => r.stored) && <div className="dim" style={{ marginBottom: 8 }}>{reset(false)}</div>}
      <div className="dim" style={{ marginBottom: 8 }}>Keys are stored encrypted in the data folder (<code>provider-keys.json</code>, with the encryption key in <code>secrets.key</code>). Anyone who can read the whole data folder as your user can decrypt them. An environment variable, when set, is used instead. A key never turns cloud use on: that stays with the cloud setting.</div>
      {rows.length === 0 ? (problem ? null : <div className="card dim">No provider here needs a key. Cloud providers and providers with an API key variable appear here once they are configured (see docs/09-CONFIGURATION.md).</div>) : (
        <table>
          <thead><tr><th>Provider</th><th>Kind</th><th>Key in use</th><th>Stored key</th><th>Updated</th><th /></tr></thead>
          <tbody>{rows.map((r) => (
            <tr key={r.provider}>
              <td><b>{r.provider}</b>{r.cloud && <span className="pill warn" style={{ marginLeft: 6 }}>cloud</span>}{!r.enabled && <span className="pill" style={{ marginLeft: 6 }}>disabled</span>}</td>
              <td className="dim">{r.kind}</td>
              <td>{r.source === "environment" ? <span className="pill ok">● env {r.apiKeyEnv}</span> : r.source === "stored" ? <span className="pill ok">● stored</span> : <span className="pill bad">✖ none</span>}</td>
              <td className="mono">{r.stored ? (r.hint ?? "set") : <span className="dim">—</span>}</td>
              <td className="dim">{r.updatedAt ? when(r.updatedAt) : "—"}</td>
              <td>
                <div className="row">
                  <button className="btn ghost" onClick={() => { act.clear(); setEditing(r.provider); setValue(""); }}>{r.stored ? "Replace" : "Add key"}</button>
                  {r.stored && <button className="btn ghost" disabled={act.busy} onClick={() => {
                    if (confirm(`Remove the stored key for ${r.provider}?`)) act.run(async () => { await del("/provider-keys/" + encodeURIComponent(r.provider)); await data.reload(); });
                  }}>Remove</button>}
                </div>
              </td>
            </tr>))}</tbody>
        </table>
      )}
      {editing && (
        <Modal title={`API key for ${editing}`} onClose={() => { setValue(""); setEditing(null); }} closeOnBackdrop={false}
          footer={<><span className="grow" /><button className="btn ghost" onClick={() => { setValue(""); setEditing(null); }}>Cancel</button>
            <button className="btn" disabled={act.busy || value.trim().length < 8} onClick={() => act.run(async () => { await put("/provider-keys/" + encodeURIComponent(editing), { key: value }); setValue(""); setEditing(null); await data.reload(); })}>Save</button></>}>
          <Err e={act.error} />
          <div className="dim">The key is stored encrypted and never shown again; only its last characters appear in the table.</div>
          <input type="password" autoComplete="off" className="wide mono gap" placeholder="paste the key" value={value} onChange={(e) => setValue(e.target.value)} autoFocus />
        </Modal>
      )}
      {rows.some((r) => r.source === "environment" && r.stored) && <div className="dim gap">A provider with its environment variable set uses that variable; its stored key is kept but not used.</div>}
    </>
  );
}

const ACTIVITY_TEXT: Record<string, string> = {
  "access_token.used": "token used",
  "access_token.created": "token created",
  "access_token.revoked": "token revoked",
  "mcp_gateway.call": "MCP call",
  "mcp_gateway.published": "agent published",
  "mcp_gateway.updated": "publication changed",
  "mcp_gateway.unpublished": "agent unpublished",
  audit_passed: "audit passed",
  audit_failed: "audit failed",
};

/** Every use of an access token, every MCP gateway call and every pre-merge audit, newest first. Read from the evidence chain. */
function Activity() {
  const data = useLoad(() => get("/access-tokens/activity?take=100"), []);
  const rows: any[] = data.data ?? [];
  const detail = (r: any) => {
    let d: any = {};
    try { d = JSON.parse(r.dataJson); } catch { /* shown raw below */ }
    if (r.type === "access_token.used") return <>{d.name} <span className="dim mono">{d.method} {d.path}</span></>;
    if (r.type === "mcp_gateway.call") return <>{d.via === "owner" ? "Owner test" : d.tokenName} → <b className="mono">{d.tool}</b> <span className="dim">({d.agent}, {d.model}, {d.inputChars}→{d.outputChars} chars, {d.ms} ms)</span>{!d.ok && <span className="pill bad" style={{ marginLeft: 6 }}>{d.error}</span>}</>;
    if (r.type.startsWith("audit_")) return <span className="dim">work item {String(d.id ?? "").slice(0, 8)} · {(d.checks ?? []).map((c: any) => `${c.name}: ${c.status}`).join(" · ")}</span>;
    return <span className="dim mono">{r.dataJson.length > 140 ? r.dataJson.slice(0, 140) + "…" : r.dataJson}</span>;
  };
  return (
    <>
      <h3>Activity <button className="btn ghost" style={{ marginLeft: 8 }} onClick={() => data.reload()}>Refresh</button></h3>
      <div className="dim" style={{ marginBottom: 8 }}>Access-token use, MCP gateway calls and pre-merge audits from the evidence log. Message text sent to the gateway is never stored, only its length and a hash.</div>
      <Err e={data.error} />
      {rows.length === 0 ? <div className="card dim">Nothing yet.</div> : (
        <table>
          <thead><tr><th>When</th><th>What</th><th>Detail</th></tr></thead>
          <tbody>{rows.map((r) => (
            <tr key={r.id}>
              <td className="dim">{when(r.at)}</td>
              <td><span className={"pill " + (r.type === "audit_failed" || r.dataJson.includes('"ok":false') ? "bad" : r.type === "audit_passed" ? "ok" : "")}>{ACTIVITY_TEXT[r.type] ?? r.type}</span></td>
              <td>{detail(r)}</td>
            </tr>))}</tbody>
        </table>
      )}
    </>
  );
}
