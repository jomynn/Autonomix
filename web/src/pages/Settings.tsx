import { get } from "../api";
import { Err, useLoad } from "../ui";
import { MotionToggle } from "../motion";
import { Backups } from "./Backups";
import { OwnerConfig, ProjectRegistration } from "./OwnerConfig";

export function Settings() {
  const { data, error } = useLoad(() => get("/settings"), []);
  const { data: detected } = useLoad(() => get("/providers/detect"), []);
  return (
    <>
      <h2>Settings</h2>
      <Err e={error} />
      <div className="card"><MotionToggle /></div>
      <div className="banner">Only you, signed in with the Owner token, can change repository access and workspace settings, or make a backup, here. Access tokens and agents cannot. Everything else on this page is read-only configuration (appsettings or environment variables).</div>
      {data && (<>
        <h3>General configuration</h3>
        <div className="card"><b>Data folder</b><div className="mono">{data.dataDir}</div><div className="dim">Read-only here: it is set when Autonomix starts and changing it needs a restart.</div></div>
        <div className="card"><b>Model provider</b><div className="mono">{data.ollama.baseUrl} · default {data.ollama.defaultModel} · context {data.ollama.numCtx}</div><div className="dim">Default provider. Ollama must be on this machine; Ollama cloud models are refused.</div></div>
        <Backups />
        <h3>Providers</h3>
        <div className="banner">Cloud providers are {data.allowCloud ? "ALLOWED (AllowCloud is on): prompts for @cloud models leave this machine" : "off for agents (AllowCloud is off)"}{!data.allowCloud && data.cloudScopes?.length > 0 && <>; allowed only for: <b>{data.cloudScopes.join(", ")}</b> (kickoff documents are sent to the drafter and reviewer providers)</>}. Use a provider in an agent's model as @name/model.</div>
        {data.providers.length === 0 && <div className="dim">No extra providers configured.</div>}
        {data.providers.map((p: any) => (
          <div className="card" key={p.name}><b>{p.name}</b> <span className="dim">{p.kind} · {p.cloud ? "cloud" : "local"} · {p.enabled ? "enabled" : "disabled"}{p.fallback ? " · fallback " + p.fallback : ""}</span>
            <div className="mono">{p.baseUrl}</div>
            <div className="dim">{p.keyFrom ? `key from ${p.keyFrom} or Governance → Access: ${p.keySet ? "set" : "NOT SET"}` : "no key"}</div>
            {p.storedKeyError && <div className="bad">{p.storedKeyError}</div>}</div>
        ))}
        <div className="card"><b>Detected on this computer</b>{detected?.length ? detected.map((d: any) => <div key={d.name} className="mono">{d.name} · {d.baseUrl} · {d.models.length} models</div>) : <div className="dim">LM Studio, llama.cpp and vLLM not found on their default ports.</div>}</div>
        <OwnerConfig />
        <ProjectRegistration profiles={data.runProfiles.map((p: any) => p.id)} />
        <h3>Run profiles</h3>
        {data.runProfiles.map((p: any) => (
          <div className="card" key={p.id}><b>{p.id}</b> <span className="dim">{p.description}</span>
            <div className="mono">{p.command.join(" ")}</div>
            <div className="dim">image {p.image} · {p.imageId ? "pinned " + p.imageId.slice(0, 19) + "…" : "NOT pinned to an image id"} · {p.memoryMb} MB · {p.cpus} cpu · {p.timeoutSeconds}s · network {p.network}</div></div>
        ))}
        <div className="card"><b>Engine</b><div className="mono">{JSON.stringify(data.engine)}</div></div>
      </>)}
    </>
  );
}
