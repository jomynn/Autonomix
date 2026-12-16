import type { ReactNode } from "react";
import { href, linkClick } from "../router";
import { when } from "../ui";
import { COMPLETION, LEVEL, STATUS, failedText, runningText, statusTone } from "./model";
import type { Completion, CompletionRecord, MapNode } from "./types";

export const StatusPill = ({ status }: { status: string }) => <span className={"pill " + statusTone(status)}>{STATUS[status] ?? status}</span>;

export const CompletionPill = ({ state }: { state: Completion }) => <span className={"pill " + COMPLETION[state].tone}>{COMPLETION[state].short}</span>;

export function CompletionText({ record, state }: { record?: CompletionRecord | null; state?: Completion | null }) {
  const method = record?.method ?? state;
  if (!method) return <span className="dim">Not completed.</span>;
  return (
    <span>
      <CompletionPill state={method} /> {COMPLETION[method].long(record?.at ? ", on " + when(record.at) : "")}
      {record?.commit && <span className="dim mono"> Recorded commit {record.commit.slice(0, 12)}.</span>}
    </span>
  );
}

/** A pulsing dot for a node whose work is running, and nothing otherwise. */
export function Running({ node }: { node: MapNode }) {
  const text = runningText(node);
  return text ? <span className="map-run" role="img" aria-label={text} title={text} /> : null;
}

/** Status, verification, failures and blockers of one node, in words as well as colour. */
export function Marks({ node }: { node: MapNode }) {
  const failed = node.taskCounts ? failedText(node.taskCounts) : null;
  return (
    <span className="map-marks">
      <StatusPill status={node.status} />
      {node.completionState && <CompletionPill state={node.completionState} />}
      {failed && <span className="pill bad">{failed}</span>}
      {node.failed && node.status !== "Failed" && <span className="pill bad">run failed</span>}
      {node.openBlockers > 0 && <span className="pill bad">{node.openBlockers} open blocker{node.openBlockers > 1 ? "s" : ""}</span>}
      {node.problems.length > 0 && <span className="pill bad" title={node.problems.join("; ")}>unreadable data</span>}
    </span>
  );
}

export function NodeLink({ node, to }: { node: MapNode; to: (id: string) => string }) {
  return <a href={to(node.id)} onClick={linkClick(to(node.id))}><span className="dim">{LEVEL[node.type]}</span> {node.name}</a>;
}

/** A link out of the map, saying where it goes and whether that page can change things. */
export function Leave({ page, sub, query, children, writes }:
  { page: "Developer" | "Evidence"; sub?: string[]; query?: Record<string, string>; children: ReactNode; writes?: boolean }) {
  const to = href(page, sub ?? [], query ?? {});
  return (
    <span>
      <a href={to} onClick={linkClick(to)}>{children} ↗</a>
      <span className="dim"> {writes ? "Leaves the read-only map: that page can make changes." : "Leaves the map; that page only reads."} Back returns here.</span>
    </span>
  );
}
