import { useEffect, useMemo, useState } from "react";
import { Skeleton } from "../motion";
import { get } from "../api";
import { href, linkClick, navigate, type Route } from "../router";
import { Err, useLoad, useStateChanges, when } from "../ui";
import type { Live } from "../App";
import { Detail, TABS, type Tab } from "../map/Detail";
import { buildTree } from "../map/model";
import { isStale } from "../map/refresher";
import { useFresh } from "../map/useFresh";
import { DependencyView, ExplorerView, TreeView } from "../map/views";
import type { MapView } from "../map/types";

// The map only reads: this page and everything under ../map import no request function but `get`.

const VIEWS = { tree: "Product tree", explorer: "Modules and features", dependencies: "Dependencies" } as const;
type View = keyof typeof VIEWS;

/** /nexora-map/<projectId>?node=<id>&view=<view>&tab=<tab> — the whole state is in the address, so Back returns to it. */
export function NexoraMap({ live, route }: { live: Live; route: Route }) {
  const projects = useLoad<{ id: string; name: string }[]>(() => get("/projects"), []);
  const projectId = route.sub[0] ?? projects.data?.[0]?.id ?? "";
  return (
    <>
      <h2>NEXORA Map</h2>
      <p className="dim">This page makes no changes. Your sign-in keeps its normal permissions.</p>
      <Err e={projects.error} />
      {projects.data?.length === 0 && <p className="dim">There is no project yet.</p>}
      {projects.data && projects.data.length > 0 && (
        <label>Product{" "}
          <select value={projectId} onChange={(e) => navigate(href("NEXORA Map", [e.target.value]))}>
            {projects.data.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}
          </select>
        </label>
      )}
      {projectId ? <Project key={projectId} projectId={projectId} live={live} route={route} /> : !projects.data && !projects.error && <Skeleton lines={3} />}
    </>
  );
}

function Project({ projectId, live, route }: { projectId: string; live: Live; route: Route }) {
  const signal = useStateChanges(live, 2000);
  const map = useFresh<MapView>(projectId, () => get(`/projects/${projectId}/map`), signal);
  const [now, setNow] = useState(Date.now());
  useEffect(() => { const t = setInterval(() => setNow(Date.now()), 5000); return () => clearInterval(t); }, []);
  const tree = useMemo(() => buildTree(map.data?.nodes ?? []), [map.data]);

  const view: View = (Object.keys(VIEWS) as View[]).find((v) => v === route.query.get("view")) ?? "tree";
  const tab: Tab = TABS.find((t) => t === route.query.get("tab")) ?? "overview";
  const selected = route.query.get("node") ?? "";
  const address = (node: string, v: View = view, t: Tab = tab) =>
    href("NEXORA Map", [projectId], { node, view: v === "tree" ? "" : v, tab: t === "overview" ? "" : t });
  const to = (id: string) => address(id);
  const select = (id: string) => navigate(address(id));
  const node = tree.byId.get(selected);

  if (map.stopped) return <><Err e={map.error} /><p>Your sign-in was refused. Sign out and sign in again.</p></>;
  if (!map.data) return map.error
    ? <><Err e={map.error} /><button className="btn" onClick={map.reload}>Try again</button></>
    : <Skeleton lines={3} />;
  const data = map.data;
  return (
    <>
      <div className="row">
        <span className="dim">As of {when(data.asOf.serverTime)}. Base branch, current setting: <span className="mono">{data.project.currentBaseBranch}</span>.</span>
        {isStale(map, now) && <span className="pill warn">May be out of date</span>}
        <span className="grow" />
        <button className="btn" onClick={map.reload}>Refresh</button>
      </div>
      <Err e={map.error} />
      {!data.countsComplete && <div className="err">Some stored data cannot be read. Counts are lower bounds, and affected nodes are not treated as done.</div>}
      {data.nodes.length === 0 ? <p className="dim">This product has no modules or tasks yet. They are added through the graph API.</p> : (
        <>
          {/* Not a <nav>: the app styles every nav as its sidebar. */}
          <div className="map-tabs" role="navigation" aria-label="Map views">
            {(Object.keys(VIEWS) as View[]).map((v) => (
              <a key={v} className={"chip" + (v === view ? " on" : "")} aria-current={v === view ? "page" : undefined} href={address(selected, v)} onClick={linkClick(address(selected, v))}>{VIEWS[v]}</a>
            ))}
          </div>
          <div className={view === "tree" ? "map-split" : ""}>
            <div className="card map-main">
              {view === "tree" && <TreeView tree={tree} selected={selected} select={select} />}
              {view === "explorer" && <ExplorerView view={data} tree={tree} to={(id) => address(id, "tree")} />}
              {view === "dependencies" && <DependencyView view={data} tree={tree} selected={selected} select={select} />}
            </div>
            {node ? <Detail view={data} tree={tree} node={node} tab={tab} setTab={(t) => navigate(address(node.id, view, t), { replace: true })} to={to} />
              : view === "tree" && <section className="card map-detail"><p className="dim">{selected ? "That node is not in this product." : "Choose a node to see its details."}</p></section>}
          </div>
        </>
      )}
    </>
  );
}
