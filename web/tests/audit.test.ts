import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { modelText } from "../src/map/model.ts";
import { modelOf, resultText, whoText } from "../src/auditText.ts";
import { toggleScope } from "../src/scopes.ts";

const read = (p: string) => readFileSync(new URL("../src/" + p, import.meta.url), "utf8");

test("who asked is said as recorded, and a missing value is not guessed", () => {
  assert.equal(whoText("owner"), "Owner");
  assert.equal(whoText("access-token 0123456789abcdef ci 1"), "token ci 1 (id 01234567…)");
  assert.equal(whoText(null), "not recorded");
  assert.equal(whoText(undefined), "not recorded");
});

test("an audit that cannot be read is never shown as passed", () => {
  assert.deepEqual(resultText({ passed: true, unreadable: true }), { text: "cannot be read", tone: "bad" });
  assert.equal(resultText({ passed: null, unreadable: false }).tone, "bad");
  assert.equal(resultText({ passed: true, unreadable: false }).text, "passed");
  assert.equal(resultText({ passed: false, unreadable: false }).text, "failed");
});

test("the audit scope stands alone", () => {
  assert.deepEqual(toggleScope(["read", "tasks:create"], "audit:read"), ["audit:read"]);
  assert.deepEqual(toggleScope(["audit:read"], "read"), ["read"]);
  assert.deepEqual(toggleScope(["read"], "tasks:create"), ["read", "tasks:create"]);
  assert.deepEqual(toggleScope(["audit:read"], "audit:read"), []);
});

test("every earlier page keeps its address and the audit page is in Governance", () => {
  const pages = [...read("router.ts").match(/PAGES = \[(.*?)\]/s)![1].matchAll(/"([^"]+)"/g)].map((m) => m[1]);
  for (const p of ["Dashboard", "Monitor", "NEXORA Map", "Agents", "Teams", "Schedules", "MCP servers", "MCP gateway", "Agent wiki", "Chat", "Developer", "Kickoff", "Approvals", "Evidence", "Access", "Settings"])
    assert.ok(pages.includes(p), p);
  assert.ok(pages.includes("Audit"));
  assert.match(read("App.tsx"), /title: "Governance", items: \[[^\]]*"Audit"/);
  for (const p of pages) assert.ok(read("App.tsx").includes(`page === "${p}"`), p + " is shown");
});

test("the audit page only reads", () => {
  const text = read("pages/Audit.tsx");
  assert.match(text, /import \{ get \} from "\.\.\/api"/);
  assert.doesNotMatch(text, /\b(fetch|post|put|del|api)\s*(<[^>]*>)?\(/);
});

test("the model of a run and of an audit is the recorded one, or is said to be missing", () => {
  const run = (models: { provider: string; model: string }[], askedModel: string | null, modelRecorded = true) => modelText({ models, askedModel, modelRecorded });
  assert.equal(run([{ provider: "ollama", model: "qwen" }], "qwen"), "qwen (ollama)");
  assert.equal(run([{ provider: "lan2", model: "@lan2/x" }], "@lan/m"), "@lan2/x (lan2); asked for @lan/m");
  assert.equal(run([], "qwen", false), "not recorded; asked for qwen");
  assert.equal(run([], null, false), "not recorded");
  assert.equal(run([], "qwen"), "no model has answered; asked for qwen");
  assert.equal(modelOf({ model: "qwen", provider: "ollama" }), "qwen (ollama)");
  assert.equal(modelOf({ model: "qwen", provider: null }), "qwen (provider not recorded)");
  assert.equal(modelOf({ model: "qwen", provider: "none" }), "none answered (asked for qwen)");
  assert.equal(modelOf({ model: null, provider: null }), "not recorded");
});
