import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { bundleName } from "../src/saveFile.ts";

test("a bundle's file name holds only safe characters", () => {
  assert.equal(bundleName("Fix add()", "0123456789abcdef"), "audit-bundle-fix-add-01234567.json");
  assert.equal(bundleName("../../etc/passwd", "ab/../c"), "audit-bundle-etc-passwd-abc.json");
  assert.equal(bundleName("งาน", "0123456789"), "audit-bundle-01234567.json");
});

test("the node panel offers the export and only reads it", () => {
  const text = readFileSync(new URL("../src/map/Detail.tsx", import.meta.url), "utf8");
  assert.match(text, /Export for audit/);
  assert.match(text, /get\(`\/nodes\/\$\{node\.id\}\/export`\)/);
});
