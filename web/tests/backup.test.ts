import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { diskWarning, scheduleText, sizeText, stateText, type Backup } from "../src/backupText.ts";

const b = (x: Partial<Backup>): Backup => ({ name: "n", readable: true, createdAt: null, reason: null, bytes: 0, evidenceRecords: 1, schemaVersion: 3, problem: null, ...x });

test("a damaged or unreadable backup is never shown as good", () => {
  assert.deepEqual(stateText(b({})), { text: "passed when made", tone: "ok" });
  assert.equal(stateText(b({ problem: "x" })).tone, "bad");
  assert.equal(stateText(b({ readable: false })).tone, "bad");
});

test("sizes and the schedule are said plainly", () => {
  assert.equal(sizeText(10), "1 kB");
  assert.equal(sizeText(1_500_000), "1.5 MB");
  assert.equal(sizeText(2_000_000_000), "2.0 GB");
  assert.match(scheduleText(0), /off/);
  assert.match(scheduleText(1), /1 hour old/);
  assert.match(scheduleText(24), /24 hours old/);
});

test("Settings has the backup button, and says what a backup leaves out", () => {
  const page = readFileSync(new URL("../src/pages/Backups.tsx", import.meta.url), "utf8");
  assert.match(page, /Back up now/);
  assert.match(page, /Owner token, provider keys/);
  assert.match(readFileSync(new URL("../src/pages/Settings.tsx", import.meta.url), "utf8"), /<Backups \/>/);
});

test("the disk warning goes away only for a disk that is known to be another one", () => {
  assert.equal(diskWarning("different"), null);
  assert.match(diskWarning("same")!, /same disk/);
  for (const d of ["unknown", "", "DIFFERENT", undefined]) assert.match(diskWarning(d)!, /cannot tell/);
  for (const d of ["same", "unknown"]) assert.match(diskWarning(d)!, /Autonomix:Backup:Folder/);
});

test("Settings shows the disk warning", () => {
  const page = readFileSync(new URL("../src/pages/Backups.tsx", import.meta.url), "utf8");
  assert.match(page, /diskWarning\(d\.disk\)/);
  assert.match(page, /role="note"/);
});
