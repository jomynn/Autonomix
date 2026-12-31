import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { tokenAction } from "../src/tokenAction.ts";

test("an active token can be revoked, a revoked one only gets its missing record", () => {
  assert.equal(tokenAction({ status: "active" }), "revoke");
  assert.equal(tokenAction({ status: "revoked", revocationRecordMissing: true }), "record");
  assert.equal(tokenAction({ status: "revoked", revocationRecordMissing: false }), null);
  assert.equal(tokenAction({ status: "revoked" }), null);
  assert.equal(tokenAction({ status: "expired" }), null);
});

test("the Access page offers to write a missing record, and does not hide it behind the active status", () => {
  const page = readFileSync(new URL("../src/pages/Access.tsx", import.meta.url), "utf8");
  assert.match(page, /tokenAction\(t\) === "record"/);
  assert.match(page, /Write missing record/);
});
