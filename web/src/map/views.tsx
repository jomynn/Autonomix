import { useEffect, useRef, useState, type KeyboardEvent } from "react";
import { LEVEL, STATUS, ancestors, chainOf, layers, progressText, reveal, runningText, visibleRows, type Tree } from "./model";
import { Marks, NodeLink, Running, StatusPill } from "./parts";
import type { MapNode, MapView } from "./types";

type Pick = { selected: string; select: (id: string) => void };

export function TreeView({ tree, selected, select }: { tree: Tree } & Pick) {
  const [toggled, setToggled] = useState<ReadonlySet<string>>(new Set());
  // Only when the selection changes: a parent the reader closes afterwards stays closed.
  useEffect(() => { setToggled((t) => reveal(tree, t, selected)); }, [selected]); // eslint-disable-line react-hooks/exhaustive-deps
  const [filter, setFilter] = useState("");
  const [status, setStatus] = useState("");
  const box = useRef<HTMLUListElement>(null);
  const rows = visibleRows(tree, toggled, filter, status);
  const toggle = (id: string) => setToggled((t) => { const n = new Set(t); if (!n.delete(id)) n.add(id); return n; });
  const focusRow = (i: number) => box.current?.querySelectorAll<HTMLElement>("[role=treeitem]")[i]?.focus();
  const key = (e: KeyboardEvent, i: number) => {
    const r = rows[i];
    if (e.key === "ArrowDown") focusRow(Math.min(i + 1, rows.length - 1));
    else if (e.key === "ArrowUp") focusRow(Math.max(i - 1, 0));
    else if (e.key === "ArrowRight") { if (r.hasChildren && !r.open) toggle(r.node.id); else if (r.hasChildren) focusRow(i + 1); }
    else if (e.key === "ArrowLeft") {
      if (r.hasChildren && r.open) toggle(r.node.id);
      else focusRow(rows.findIndex((x) => x.node.id === r.node.parentId));
    }
    else if (e.key === "Enter" || e.key === " ") select(r.node.id);
    else return;
    e.preventDefault();
  };
  // One row is in the tab order; arrows move from there.
  const entry = rows.some((r) => r.node.id === selected) ? selected : rows[0]?.node.id;
  return (
    <>
      <div className="row">
        <input aria-label="Filter by name" placeholder="filter by name" value={filter} onChange={(e) => setFilter(e.target.value)} />
        <select aria-label="Filter by status" value={status} onChange={(e) => setStatus(e.target.value)}>
          <option value="">any status</option>
          {Object.entries(STATUS).map(([k, v]) => <option key={k} value={k}>{v}</option>)}
        </select>
      </div>
      {rows.length === 0 && <p className="dim">Nothing matches.</p>}
      <ul className="map-tree" role="tree" aria-label="Product tree" ref={box}>
        {rows.map((r, i) => (
          <li key={r.node.id} role="treeitem" aria-level={r.depth + 1} aria-expanded={r.hasChildren ? r.open : undefined} aria-selected={r.node.id === selected}
            tabIndex={r.node.id === entry ? 0 : -1} className={(r.node.id === selected ? "on" : "") + (runningText(r.node) ? " running" : "")} style={{ paddingLeft: 8 + r.depth * 18 }}
            onClick={() => select(r.node.id)} onKeyDown={(e) => key(e, i)}>
            {r.hasChildren
              ? <button className="map-twist" tabIndex={-1} aria-label={r.open ? "Collapse" : "Expand"} onClick={(e) => { e.stopPropagation(); toggle(r.node.id); }}>{r.open ? "▾" : "▸"}</button>
              : <span className="map-twist" aria-hidden>·</span>}
            <span className="dim map-level">{LEVEL[r.node.type]}</span> <Running node={r.node} /><span className="map-name">{r.node.name}</span> <Marks node={r.node} />
          </li>
        ))}
      </ul>
    </>
  );
}

const EXPLORED = ["Module", "Feature", "SubFeature"] as const;
const PLURAL = { Module: "Modules", Feature: "Capabilities", SubFeature: "Features" } as const;

/** Modules, capabilities and features side by side with how far each one is. */
export function ExplorerView({ view, tree, to }: { view: MapView; tree: Tree; to: (id: string) => string }) {
  const [level, setLevel] = useState<(typeof EXPLORED)[number]>("Module");
  const nodes = view.nodes.filter((n) => n.type === level);
  return (
    <>
      <div className="row" role="group" aria-label="Level">
        {EXPLORED.map((l) => <button key={l} className={"chip" + (l === level ? " on" : "")} aria-pressed={l === level} onClick={() => setLevel(l)}>
          {PLURAL[l]} ({view.nodes.filter((n) => n.type === l).length})</button>)}
      </div>
      {nodes.length === 0 ? <p className="dim">There is no {LEVEL[level].toLowerCase()} in this project.</p> : (
        <table><thead><tr><th>{LEVEL[level]}</th><th>Under</th><th>State</th><th>Tasks</th></tr></thead>
          <tbody>{nodes.map((n) => (
            <tr key={n.id} className={runningText(n) ? "running" : ""}>
              <td><Running node={n} /><NodeLink node={n} to={to} /></td>
              <td className="dim">{ancestors(tree, n.id).reverse().map((p) => p.name).join(" › ") || "—"}</td>
              <td><Marks node={n} /></td>
              <td>{n.taskCounts && progressText(n.taskCounts)}</td>
            </tr>))}</tbody></table>
      )}
    </>
  );
}

const W = 180, H = 46, GAP_X = 60, GAP_Y = 14;

export function DependencyView({ view, tree, selected, select }: { view: MapView; tree: Tree } & Pick) {
  const [all, setAll] = useState(false);
  const linked = new Set(view.dependencies.flatMap((d) => [d.predecessorId, d.successorId]));
  const focus = !all && linked.has(selected);
  const ids = focus ? chainOf(view.dependencies, selected) : linked;
  const columns = layers(view.dependencies, new Set([...ids].filter((i) => tree.byId.has(i))));
  const at = new Map<string, { x: number; y: number }>();
  columns.forEach((c, x) => c.forEach((id, y) => at.set(id, { x: x * (W + GAP_X), y: y * (H + GAP_Y) })));
  const width = Math.max(1, columns.length) * (W + GAP_X), height = Math.max(1, ...columns.map((c) => c.length)) * (H + GAP_Y);
  const links = view.dependencies.filter((d) => at.has(d.predecessorId) && at.has(d.successorId));
  if (view.dependencies.length === 0) return <p className="dim">This project has no dependencies.</p>;
  const node = (id: string): MapNode => tree.byId.get(id)!;
  return (
    <>
      <div className="row">
        <span className="dim">{focus ? `The chain through ${node(selected).name}.` : "Every dependency in the project."} An arrow goes from a prerequisite to what waits for it.
          A solid line is satisfied (done and verified); a dashed one is not. A moving line leads into work that is running.</span>
        {linked.has(selected) && <button className="chip" aria-pressed={all} onClick={() => setAll(!all)}>{all ? "Show the selected chain" : "Show all"}</button>}
      </div>
      <div className="map-graph">
        <div style={{ position: "relative", width, height }}>
          <svg width={width} height={height} aria-hidden="true">
            <defs><marker id="map-head" markerUnits="userSpaceOnUse" markerWidth="8" markerHeight="8" refX="7" refY="4" orient="auto"><path d="M0 0L8 4L0 8z" fill="currentColor" /></marker></defs>
            {links.map((d) => {
              const a = at.get(d.predecessorId)!, b = at.get(d.successorId)!;
              return <path key={d.id} className={runningText(node(d.successorId)) ? "map-flow" : undefined} d={`M${a.x + W} ${a.y + H / 2} C${a.x + W + GAP_X / 2} ${a.y + H / 2} ${b.x - GAP_X / 2} ${b.y + H / 2} ${b.x} ${b.y + H / 2}`}
                fill="none" stroke="currentColor"
                strokeDasharray={runningText(node(d.successorId)) ? "9 5" : node(d.predecessorId).unlockEligible ? undefined : "5 4"} markerEnd="url(#map-head)" />;
            })}
          </svg>
          {[...at].map(([id, p]) => (
            <button key={id} className={"map-box" + (id === selected ? " on" : "") + (runningText(node(id)) ? " running" : "")} style={{ left: p.x, top: p.y, width: W, height: H }} onClick={() => select(id)}
              title={`${LEVEL[node(id).type]} ${node(id).name}`}>
              <span className="map-name"><Running node={node(id)} />{node(id).name}</span>
              <span className="dim">{LEVEL[node(id).type]} · {STATUS[node(id).status]}{node(id).status === "Done" && !node(id).unlockEligible ? " (not verified)" : ""}</span>
            </button>
          ))}
        </div>
      </div>
      <details>
        <summary>As a list</summary>
        <ul className="map-list">{links.map((d) => (
          <li key={d.id}>{node(d.successorId).name} waits for {node(d.predecessorId).name} <StatusPill status={node(d.predecessorId).status} />
            {node(d.predecessorId).unlockEligible ? " satisfied" : " not satisfied"}</li>))}</ul>
      </details>
    </>
  );
}
