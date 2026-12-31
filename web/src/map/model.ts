// Everything the NEXORA Map works out from the server's answers. No React and no requests, so it can be tested on its own.
import type { AgentTask, Anchor, Completion, Dependency, MapNode, NodeType, TaskCounts } from "./types.ts";

/** The product's names for the levels. The stored names differ: a stored "Feature" is a capability, and so on down. */
export const LEVEL: Record<NodeType, string> = {
  Module: "Module", Feature: "Capability", SubFeature: "Feature", SubFeatureItem: "SubFeature", Task: "Task", Unrecognized: "Unreadable level",
};

export const STATUS: Record<string, string> = {
  Deferred: "Deferred", Blocked: "Blocked", Done: "Done", InProgress: "In progress", Verifying: "Verifying",
  AwaitingOwner: "Awaiting Owner", AwaitingMerge: "Awaiting merge", Failed: "Failed", Locked: "Locked", Available: "Available", Planned: "Planned",
};

export function statusTone(status: string): "ok" | "bad" | "warn" | "info" {
  if (status === "Done") return "ok";
  if (status === "Blocked" || status === "Failed") return "bad";
  if (status === "InProgress" || status === "Verifying" || status === "AwaitingOwner" || status === "AwaitingMerge") return "warn";
  return "info";
}

export const COMPLETION: Record<Completion, { short: string; tone: "ok" | "warn" | "bad"; long: (on: string) => string }> = {
  VerifiedMerge: { short: "Verified", tone: "ok", long: (on) => `Verified at merge${on}. Not rechecked since.` },
  OwnerAttested: { short: "Attested", tone: "warn", long: (on) => `Attested by the Owner${on}. Content not compared. Not rechecked since. It unlocks nothing.` },
  Unresolved: { short: "Unresolved", tone: "bad", long: () => "Completed, method not recorded or not recognised. Neither verified nor attested. It unlocks nothing." },
};

export const ANCHOR: Record<Anchor, string> = {
  Chain: "the node's id is inside the hashed record",
  Table: "linked through a database column, which the hash chain does not cover",
  Cited: "attached to a blocker by the Owner",
};

/** "3 failed", "at least 2 failed" or "failed: unknown": an incomplete count is never shown as a plain number or as zero. */
export function failedText(c: TaskCounts): string | null {
  if (c.complete) return c.failed > 0 ? `${c.failed} failed` : null;
  return c.failed > 0 ? `at least ${c.failed} failed` : "failed: unknown";
}

export function progressText(c: TaskCounts): string {
  const parts = [`${c.verified} of ${c.complete ? "" : "at least "}${c.total} tasks verified`];
  if (c.attested) parts.push(`${c.attested} attested`);
  if (c.unresolved) parts.push(`${c.unresolved} unresolved`);
  if (c.running) parts.push(`${c.running} running`);
  if (c.deferred) parts.push(`${c.deferred} deferred`);
  return parts.join(" · ");
}

/**
 * What to say about a node whose work is running right now, or null. A task is running while it is developed, verified or reviewed; a parent
 * while any task under it is. Waiting for the Owner or for a merge is not running.
 */
// The work item states in which the platform is busy. The node's own status is not used: a blocker put on during a run hides it there.
const RUNNING: Record<string, string> = { Developing: "developing", Verifying: "verifying", Reviewing: "in review" };

export function runningText(node: MapNode): string | null {
  if (node.taskCounts) {
    const n = node.taskCounts.running;
    return n > 0 ? `${n} task${n > 1 ? "s" : ""} running under this` : null;
  }
  const doing = node.openWorkItem && RUNNING[node.openWorkItem.status];
  return doing ? `Work is running: ${doing}` : null;
}

export type Tree = { roots: MapNode[]; children: Map<string, MapNode[]>; byId: Map<string, MapNode> };

export function buildTree(nodes: MapNode[]): Tree {
  const byId = new Map(nodes.map((n) => [n.id, n]));
  const children = new Map<string, MapNode[]>();
  const roots: MapNode[] = [];
  for (const n of nodes) {
    if (n.parentId && byId.has(n.parentId)) children.set(n.parentId, [...(children.get(n.parentId) ?? []), n]);
    else roots.push(n);
  }
  return { roots, children, byId };
}

/** The node's parents, nearest first. */
export function ancestors(tree: Tree, id: string): MapNode[] {
  const found: MapNode[] = [];
  const seen = new Set([id]);
  for (let p = tree.byId.get(id)?.parentId; p && !seen.has(p); p = tree.byId.get(p)?.parentId) {
    seen.add(p);
    const node = tree.byId.get(p);
    if (node) found.push(node);
  }
  return found;
}

export type Row = { node: MapNode; depth: number; hasChildren: boolean; open: boolean };

/** Small trees start fully open; large ones show the top two levels. */
export const openByDefault = (total: number, depth: number) => total <= 200 || depth < 1;

/**
 * The rows the tree shows. With a filter, every match and the parents leading to it are shown, opened, whatever was collapsed.
 * `toggled` holds the nodes whose open state the reader has flipped.
 */
export function visibleRows(tree: Tree, toggled: ReadonlySet<string>, filter = "", status = ""): Row[] {
  const text = filter.trim().toLowerCase();
  const filtering = text !== "" || status !== "";
  const wanted = new Set<string>();
  if (filtering)
    for (const n of tree.byId.values())
      if ((text === "" || n.name.toLowerCase().includes(text)) && (status === "" || n.status === status))
        for (const x of [n, ...ancestors(tree, n.id)]) wanted.add(x.id);
  const rows: Row[] = [];
  const walk = (nodes: MapNode[], depth: number) => {
    for (const node of nodes) {
      if (filtering && !wanted.has(node.id)) continue;
      const kids = tree.children.get(node.id) ?? [];
      const open = filtering || openByDefault(tree.byId.size, depth) !== toggled.has(node.id);
      rows.push({ node, depth, hasChildren: kids.length > 0, open });
      if (open) walk(kids, depth + 1);
    }
  };
  walk(tree.roots, 0);
  return rows;
}

/** The toggles that leave every parent of a node open, so that a linked or bookmarked node is on screen. */
export function reveal(tree: Tree, toggled: ReadonlySet<string>, id: string): ReadonlySet<string> {
  const parents = ancestors(tree, id);
  const next = new Set(toggled);
  parents.forEach((p, i) => {
    const depth = parents.length - 1 - i;
    if (openByDefault(tree.byId.size, depth)) next.delete(p.id);
    else next.add(p.id);
  });
  return next;
}

/** Everything the node depends on and everything that depends on it, through any number of links, including the node. */
export function chainOf(dependencies: Dependency[], id: string): Set<string> {
  const found = new Set([id]);
  for (const [from, to] of [["successorId", "predecessorId"], ["predecessorId", "successorId"]] as const) {
    const todo = [id];
    const seen = new Set([id]);
    while (todo.length) {
      const at = todo.pop()!;
      for (const d of dependencies)
        if (d[from] === at && !seen.has(d[to])) { seen.add(d[to]); found.add(d[to]); todo.push(d[to]); }
    }
  }
  return found;
}

/** Columns for drawing: a node sits one column right of the furthest thing it waits for. A loop in bad data cannot hang it. */
export function layers(dependencies: Dependency[], ids: ReadonlySet<string>): string[][] {
  const links = dependencies.filter((d) => ids.has(d.predecessorId) && ids.has(d.successorId));
  const level = new Map<string, number>([...ids].map((id) => [id, 0]));
  for (let pass = 0; pass < ids.size; pass++) {
    let moved = false;
    for (const d of links) {
      const need = level.get(d.predecessorId)! + 1;
      if (level.get(d.successorId)! < need && need < ids.size) { level.set(d.successorId, need); moved = true; }
    }
    if (!moved) break;
  }
  const columns: string[][] = [];
  for (const [id, l] of level) (columns[l] ??= []).push(id);
  return columns.filter(Boolean);
}

/** The models that answered in a run, as recorded. What was not recorded is said, and the agent's present model is never shown in its place. */
export function modelText(run: Pick<AgentTask, "models" | "askedModel" | "modelRecorded">): string {
  const asked = run.askedModel ? `asked for ${run.askedModel}` : "";
  const used = run.models.map((m) => `${m.model} (${m.provider})`);
  if (!run.modelRecorded) used.push("not recorded");
  if (used.length === 0) used.push("no model has answered");
  // Which one was asked is worth saying only where the answer does not already say it.
  return used.join(", ") + (asked && !(run.models.length === 1 && run.modelRecorded && run.models[0].model === run.askedModel) ? `; ${asked}` : "");
}
