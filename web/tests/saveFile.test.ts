import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { EXPORT_WARNING, bundleName, exportBundle } from "../src/saveFile.ts";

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

test("before an export the Owner is told that it holds records of other work, and can stop", async () => {
  assert.match(EXPORT_WARNING, /other work/);
  const did: string[] = [];
  const run = (yes: boolean) => exportBundle({ id: "0123456789", name: "Fix" }, {
    ask: (text) => { did.push(text); return yes; },
    read: async () => { did.push("read"); return { a: 1 }; },
    save: (name) => { did.push("save " + name); },
  });
  assert.equal(await run(false), null);
  assert.deepEqual(did, [EXPORT_WARNING]);                       // nothing is read or saved
  did.length = 0;
  assert.equal(await run(true), "audit-bundle-fix-01234567.json");
  assert.deepEqual(did, [EXPORT_WARNING, "read", "save audit-bundle-fix-01234567.json"]);
});

test("the export button always goes through that question", () => {
  const text = readFileSync(new URL("../src/map/Detail.tsx", import.meta.url), "utf8");
  assert.match(text, /exportBundle\(node, \{ ask: \(t\) => confirm\(t\), read: \(\) => get\(/);
  assert.equal(text.match(/\/export/g)?.length, 1);               // no other way to it in the panel
});
