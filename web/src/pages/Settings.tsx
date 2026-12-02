import { get } from "../api";
import { Err, useLoad } from "../ui";

export function Settings() {
  const { data, error } = useLoad(() => get("/settings"), []);
  return (
    <>
      <h2>Settings</h2>
      <Err e={error} />
      <div className="banner">Read-only here. These are the Owner's configuration (appsettings or environment variables). No agent can change them.</div>
      {data && (<>
        <div className="card"><b>Data folder</b><div className="mono">{data.dataDir}</div></div>
        <div className="card"><b>Model provider</b><div className="mono">{data.ollama.baseUrl} · default {data.ollama.defaultModel} · context {data.ollama.numCtx}</div><div className="dim">Loopback only. Cloud-hosted models are refused.</div></div>
        <div className="card"><b>Repositories may only be registered under</b>{data.allowedRepositoryRoots.map((r: string) => <div key={r} className="mono">{r}</div>)}<div className="dim">Disposable areas only (decision Q10).</div></div>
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
