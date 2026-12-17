// The two animation views never browser-checked before, and a sweep that operates every map control.
import { readFileSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { S, open } from "./cdp.mjs";
const info = JSON.parse(readFileSync(S + "/ui/info.json", "utf8"));
const token = readFileSync(info.data + "/owner-token", "utf8").trim();   // throwaway instance; never printed
const call = async (path, body) => {
  const r = await fetch(info.url + "/api" + path, { method: "POST", headers: { Authorization: "Bearer " + token, "Content-Type": "application/json" }, body: JSON.stringify(body) });
  return { status: r.status, text: await r.text() };
};
// Starting under a blocked parent is refused by the platform; record that, then use an unblocked task.
const refused = await call("/work-items", { projectId: info.project, title: "Audit attempt", prompt: "p", writeRoots: ["src"], nodeId: info.ids["Audit trail"] });
console.log("note: work on a task under a blocked parent ->", refused.status, refused.text.slice(0, 200));
const summary = JSON.parse((await call(`/projects/${info.project}/nodes`, { nodeType: "Task", name: "Summary", parentNodeId: info.ids["Reports"] })).text).id;
await call("/dependencies", { predecessorNodeId: info.ids["Print layout"], successorNodeId: summary });
const made = await call("/work-items", { projectId: info.project, title: "Summary attempt", prompt: "p", writeRoots: ["src"], nodeId: summary });
if (made.status >= 300) throw new Error("work item " + made.status + " " + made.text);
const db = new DatabaseSync(info.data + "/autonomix.db");
db.prepare("UPDATE WorkItem SET Status = 'Developing' WHERE Id = ?").run(JSON.parse(made.text).id);
db.close();
const b = await open();
let pass = 0, fail = 0;
const record = (ok, name) => { ok ? pass++ : fail++; console.log((ok ? "PASS " : "FAIL ") + name); };
const check = async (name, e) => record(await b.until(e, 8000), name);
const clickText = (sel, t) => b.run(`(()=>{const e=[...document.querySelectorAll(${JSON.stringify(sel)})].find(x=>x.innerText.includes(${JSON.stringify(t)}));if(!e)throw new Error('no '+${JSON.stringify(t)});e.click();return true})()`);
const moves = async (name, expr) => { const a = await b.run(expr); await b.sleep(250); const c = await b.run(expr); record(a !== c, `${name} (${a} -> ${c})`); };
const reduce = (on) => b.send("Emulation.setEmulatedMedia", { features: [{ name: "prefers-reduced-motion", value: on ? "reduce" : "no-preference" }] });
try {
  await b.size(1440, 900);
  await b.goto(info.url + "/");
  await b.run(`sessionStorage.setItem('autonomix.owner-token', ${JSON.stringify(token)})`);
  await reduce(false);

  await b.goto(info.url + "/nexora-map?view=explorer");
  const rows = "[...document.querySelectorAll('.map-main tbody tr')].map(r=>(r.classList.contains('running')?'+':'-')+r.cells[0].innerText.trim()).join()";
  await b.until("document.querySelectorAll('.map-main tbody tr').length === 2");
  console.log("note: explorer rows:", await b.run(rows));
  await check("explorer: only the running module's row moves", `${rows} === '-Module Equipment,+Module Reports'`);
  await check("explorer: the running cells sweep, the quiet cells do not", "getComputedStyle(document.querySelector('tr.running > td')).animationName === 'map-sweep' && getComputedStyle(document.querySelector('.map-main tbody tr:not(.running) > td')).animationName === 'none'");
  await moves("explorer: the sweep position changes over time", "getComputedStyle(document.querySelector('tr.running > td')).backgroundPositionX");
  await b.shot("11-running-explorer");

  await b.goto(info.url + "/nexora-map?view=dependencies");
  await check("dependencies: the drawing is there", "document.querySelectorAll('.map-graph path[marker-end]').length === 4");
  await check("dependencies: exactly one line flows, into the running task", "document.querySelectorAll('.map-graph path.map-flow').length === 1 && getComputedStyle(document.querySelector('path.map-flow')).animationName === 'map-flow' && [...document.querySelectorAll('.map-box.running .map-name')].map(x=>x.innerText).join() === 'Summary'");
  await check("dependencies: quiet lines do not move", "[...document.querySelectorAll('.map-graph path[marker-end]:not(.map-flow)')].every(p=>getComputedStyle(p).animationName === 'none')");
  await check("dependencies: the arrowhead keeps one size whatever the line width", "document.querySelector('#map-head').getAttribute('markerUnits') === 'userSpaceOnUse'");
  await moves("dependencies: the dash offset changes over time", "getComputedStyle(document.querySelector('path.map-flow')).strokeDashoffset");
  await b.shot("12-flowing-line");
  await reduce(true);
  await check("reduced motion: the line and the box stop", "getComputedStyle(document.querySelector('path.map-flow')).animationName === 'none' && getComputedStyle(document.querySelector('.map-box.running')).animationName === 'none'");
  await b.goto(info.url + "/nexora-map?view=explorer");
  await check("reduced motion: the explorer row stops", "getComputedStyle(document.querySelector('tr.running > td')).animationName === 'none'");
  await reduce(false);

  // Read-only sweep: every control the map offers, on every node and tab.
  await b.goto(info.url + "/nexora-map");
  await check("sweep: tree loaded", "document.querySelectorAll('[role=treeitem]').length === 12");
  const from = b.requests.length;
  let clicks = 0;
  for (const id of [...Object.values(info.ids), summary]) {
    await b.goto(info.url + `/nexora-map/${info.project}?node=${id}`);
    await b.until("document.querySelectorAll('[role=tab]').length > 0");
    for (const tab of ["Overview", "Impact", "Work and agents", "Evidence"]) {
      await clickText("[role=tab]", tab); await b.sleep(120); clicks++;
      const n = await b.run("document.querySelectorAll('.map-detail button:not([role=tab])').length");
      for (let i = 0; i < n; i++) { await b.run(`document.querySelectorAll('.map-detail button:not([role=tab])')[${i}]?.click()`); await b.sleep(80); clicks++; }
    }
  }
  for (const view of ["Modules and features", "Dependencies", "Product tree"]) {
    await clickText(".map-tabs a", view); await b.sleep(200); clicks++;
    const n = await b.run("document.querySelectorAll('.map-main button, .map-main a').length");
    for (let i = 0; i < n; i++) {
      await b.run(`document.querySelectorAll('.map-main button, .map-main a')[${i}]?.click()`); await b.sleep(80); clicks++;
      await b.run(`[...document.querySelectorAll('.map-tabs a')].find(x=>x.innerText===${JSON.stringify(view)})?.click()`);
    }
  }
  await clickText("button", "Refresh"); await b.sleep(500); clicks++;
  await check("the map page has no form, text area or editable element", "document.querySelectorAll('.map-main form, .map-detail form, .map-main textarea, .map-detail textarea, [contenteditable=true]').length === 0");
  const api = b.requests.slice(from).filter((r) => r.url.includes("/api/"));
  const writes = api.filter((r) => r.method !== "GET");
  record(writes.length === 0 && api.length > 20, `${clicks} clicks made ${api.length} API requests, ${writes.length} not GET`);
  if (writes.length) console.log(writes.slice(0, 5));
  const unexpected = b.errors.filter((e) => !/400 \(Bad Request\)/.test(e));
  record(unexpected.length === 0, "no script errors " + unexpected.slice(0, 3));
} finally {
  console.log(`${pass} passed, ${fail} failed`);
  b.close();
}
