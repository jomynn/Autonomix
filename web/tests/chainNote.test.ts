import test from "node:test";
import assert from "node:assert/strict";
import { chainNote } from "../src/chainNote.ts";

test("a failed checkpoint is bad and gives its reason, whatever the chain walk says", () => {
  const n = chainNote({ ok: false, records: 21, reason: "The evidence log does not match its checkpoint: the log has no record with the checkpoint's id", checkpoint: { status: "failed", message: "x" } });
  assert.equal(n.level, "bad");
  assert.match(n.text, /does not match its checkpoint/);
});

test("a missing and an unreadable checkpoint are bad", () => {
  for (const status of ["missing", "unreadable"]) assert.equal(chainNote({ ok: false, records: 3, reason: "r " + status, checkpoint: { status, message: "m" } }).level, "bad");
});

test("after a gap it says whether the later records are consistent", () => {
  const base = { ok: false, records: 9, reason: "gap or reorder: expected id 5", problems: [{ id: 6, reason: "gap or reorder: expected id 5" }] };
  assert.match(chainNote({ ...base, laterRecordsConsistent: true }).text, /consistent with each other/);
  assert.match(chainNote({ ...base, laterRecordsConsistent: false }).text, /also inconsistent/);
});

test("a baseline and a lagging checkpoint stay ok but carry their limit as a note", () => {
  for (const status of ["baseline", "writeFailed", "behind"]) {
    const n = chainNote({ ok: true, records: 15, reason: null, checkpoint: { status, message: "limit " + status } });
    assert.deepEqual(n, { level: "note", text: "limit " + status });
  }
});

test("a healthy log is intact", () => {
  assert.deepEqual(chainNote({ ok: true, records: 4, reason: null, checkpoint: { status: "ok", message: "" } }), { level: "ok", text: "intact · 4 records" });
});
