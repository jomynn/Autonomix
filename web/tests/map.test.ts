// Run with `npm test` (Node's own test runner, which strips the types; no extra packages).
import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync, readdirSync } from "node:fs";
import { COMPLETION, LEVEL, ancestors, buildTree, chainOf, failedText, layers, openByDefault, progressText, reveal, runningText, visibleRows } from "../src/map/model.ts";
import { STALE_MS, createRefresher, isStale, type Fresh } from "../src/map/refresher.ts";
import type { MapNode, TaskCounts } from "../src/map/types.ts";

const node = (id: string, parentId: string | null = null, more: Partial<MapNode> = {}): MapNode => ({
  id, parentId, type: "Task", name: id, priority: 0, deferred: false, status: "Available", canStart: true, reason: "", waitingOn: [],
  blockerCount: 0, openBlockers: 0, completionState: null, completion: null, unlockEligible: false, failed: false, taskCounts: null,
  openWorkItem: null, problems: [], ...more,
});
const counts = (more: Partial<TaskCounts>): TaskCounts =>
  ({ total: 3, verified: 1, attested: 0, unresolved: 0, running: 0, failed: 0, deferred: 0, complete: true, ...more });
const link = (from: string, to: string) => ({ id: from + to, predecessorId: from, successorId: to });

const five = [node("module"), node("capability", "module"), node("feature", "capability"), node("sub", "feature"), node("task", "sub", { status: "Failed" })];

test("the levels carry the product's names", () => {
  assert.deepEqual([LEVEL.Module, LEVEL.Feature, LEVEL.SubFeature, LEVEL.SubFeatureItem, LEVEL.Task], ["Module", "Capability", "Feature", "SubFeature", "Task"]);
});

test("a tree of five levels keeps every node, and a node with a missing parent shows at the top", () => {
  const tree = buildTree([...five, node("lost", "gone")]);
  assert.deepEqual(tree.roots.map((n) => n.id), ["module", "lost", "deliberately-wrong"]);
  assert.deepEqual(ancestors(tree, "task").map((n) => n.id), ["sub", "feature", "capability", "module"]);
  assert.deepEqual(visibleRows(tree, new Set()).map((r) => [r.node.id, r.depth]), [["module", 0], ["capability", 1], ["feature", 2], ["sub", 3], ["task", 4], ["lost", 0]]);
});

test("collapsing hides what is under a node, and a filter shows matches with their parents anyway", () => {
  const tree = buildTree(five);
  const closed = new Set(["capability"]);
  assert.deepEqual(visibleRows(tree, closed).map((r) => r.node.id), ["module", "capability"]);
  assert.deepEqual(visibleRows(tree, closed, "TASK").map((r) => r.node.id), five.map((n) => n.id));
  assert.deepEqual(visibleRows(tree, closed, "", "Failed").map((r) => r.node.id), five.map((n) => n.id));
  assert.deepEqual(visibleRows(tree, closed, "nothing"), []);
});

test("a large tree starts with two levels open", () => {
  const many = [node("m"), node("c", "m"), ...Array.from({ length: 300 }, (_, i) => node("t" + i, "c"))];
  assert.equal(visibleRows(buildTree(many), new Set()).length, 2);
  assert.equal(visibleRows(buildTree(many), new Set(["c"])).length, 302);
  assert.equal(openByDefault(200, 9), true);
});

test("selecting a deep node in a large tree opens its parents and only those", () => {
  const many = [node("m"), node("c", "m"), node("f", "c"), node("deep", "f"), ...Array.from({ length: 300 }, (_, i) => node("t" + i, "c"))];
  const tree = buildTree(many);
  assert.ok(!visibleRows(tree, new Set()).some((r) => r.node.id === "deep"));
  assert.ok(visibleRows(tree, reveal(tree, new Set(), "deep")).some((r) => r.node.id === "deep"));
  assert.ok(visibleRows(tree, reveal(tree, new Set(["m"]), "deep")).some((r) => r.node.id === "deep"));
});

test("an incomplete failed count is never shown as zero or as exact", () => {
  assert.equal(failedText(counts({})), null);
  assert.equal(failedText(counts({ failed: 2 })), "2 failed");
  assert.equal(failedText(counts({ failed: 2, complete: false })), "at least 2 failed");
  assert.equal(failedText(counts({ complete: false })), "failed: unknown");
  assert.equal(progressText(counts({ complete: false, attested: 1 })), "1 of at least 3 tasks verified · 1 attested");
});

test("completion wording says what was checked and what was not", () => {
  assert.match(COMPLETION.VerifiedMerge.long(", on 1 May"), /^Verified at merge, on 1 May\. Not rechecked since\.$/);
  assert.match(COMPLETION.OwnerAttested.long(""), /Content not compared/);
  assert.match(COMPLETION.Unresolved.long(""), /Neither verified nor attested/);
  assert.equal(COMPLETION.Unresolved.tone, "bad");
});

test("the chain of a node is everything before and after it, and nothing beside it", () => {
  const links = [link("a", "b"), link("b", "c"), link("x", "c"), link("a", "y")];
  assert.deepEqual([...chainOf(links, "b")].sort(), ["a", "b", "c"]);
});

test("columns put each node right of what it waits for, and a loop cannot hang", () => {
  assert.deepEqual(layers([link("a", "b"), link("b", "c"), link("a", "c")], new Set(["a", "b", "c"])), [["a"], ["b"], ["c"]]);
  assert.equal(layers([link("a", "b"), link("b", "a")], new Set(["a", "b"])).flat().length, 2);
});

test("one request at a time, one queued behind it, and the newest answer wins", async () => {
  const waiting: ((v: number) => void)[] = [];
  const seen: (number | null)[] = [];
  const r = createRefresher<number>(() => new Promise((done) => waiting.push(done)), (s) => seen.push(s.data));
  const first = r.request();
  void r.request(); void r.request(); void r.request();
  assert.equal(waiting.length, 1);
  waiting[0](1);
  await new Promise((done) => setImmediate(done));
  assert.equal(waiting.length, 2);
  waiting[1](2);
  await first;
  assert.deepEqual(seen, [1, 2]);
  assert.equal(waiting.length, 2);
});

test("a closed refresher publishes nothing", async () => {
  let done!: (v: number) => void;
  const seen: unknown[] = [];
  const r = createRefresher<number>(() => new Promise((d) => { done = d; }), (s) => seen.push(s));
  const running = r.request();
  r.close();
  done(1);
  await running;
  assert.deepEqual(seen, []);
});

for (const status of [401, 403])
  test(`a ${status} stops further requests and removes what was shown`, async () => {
    let calls = 0;
    let state!: Fresh<number>;
    const r = createRefresher<number>(async () => { if (++calls === 1) return 7; throw Object.assign(new Error("no"), { status }); }, (s) => { state = s; });
    await r.request();
    await r.request();
    await r.request();
    assert.deepEqual([calls, state.stopped, state.data], [2, true, null]);
  });

test("another failure keeps the last answer and marks it possibly out of date", async () => {
  let calls = 0;
  let state!: Fresh<number>;
  const r = createRefresher<number>(async () => { if (++calls === 2) throw new Error("offline"); return calls; }, (s) => { state = s; }, () => 1000);
  await r.request();
  assert.equal(isStale(state, 1000), false);
  assert.equal(isStale(state, 1000 + STALE_MS + 1), true);
  await r.request();
  assert.deepEqual([state.data, state.stopped, isStale(state, 1000)], [1, false, true]);
  await r.request();
  assert.equal(isStale(state, 1000), false);
});

test("the map's code can only read: it imports no request function but get and calls no fetch", () => {
  const src = new URL("../src/", import.meta.url);
  const files = [...readdirSync(new URL("map/", src)).map((f) => "map/" + f), "pages/NexoraMap.tsx"];
  assert.ok(files.length > 5);
  for (const file of files) {
    const text = readFileSync(new URL(file, src), "utf8");
    for (const [, names] of text.matchAll(/import\s*(?:type\s*)?\{([^}]*)\}\s*from\s*"\.\.\/api"/g)) assert.equal(names.trim(), "get", file);
    assert.doesNotMatch(text, /\b(fetch|post|put|del|api)\s*(<[^>]*>)?\(|XMLHttpRequest|sendBeacon|WebSocket|EventSource|<form\b|import \* as \w+ from "\.\.\/api"/, file);
  }
});

test("only work that is running is marked as moving", () => {
  const item = (status: string) => ({ id: "w", title: "w", status, decision: null, testsPassed: null });
  for (const [status, doing] of [["Developing", "developing"], ["Verifying", "verifying"], ["Reviewing", "in review"]])
    assert.equal(runningText(node("a", null, { status: "Blocked", openWorkItem: item(status) })), "Work is running: " + doing);
  for (const status of ["Created", "ReadyForOwner", "NeedsWork", "Failed", "Unrecognized"])
    assert.equal(runningText(node("a", null, { openWorkItem: item(status) })), null);
  assert.equal(runningText(node("a")), null);
  assert.equal(runningText(node("m", null, { type: "Module", status: "Blocked", taskCounts: counts({ running: 2 }) })), "2 tasks running under this");
  assert.equal(runningText(node("m", null, { type: "Module", status: "InProgress", taskCounts: counts({}) })), null);
});
