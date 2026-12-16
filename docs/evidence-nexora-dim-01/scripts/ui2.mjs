import { readFileSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { S, open } from "./cdp.mjs";
const info = JSON.parse(readFileSync(S + "/ui/info.json", "utf8"));
const token = readFileSync(info.data + "/owner-token", "utf8").trim();   // throwaway instance; never printed
const b = await open();
let pass = 0, fail = 0;
const check = async (name, expression) => { const ok = await b.until(expression, 8000); ok ? pass++ : fail++; console.log((ok ? "PASS " : "FAIL ") + name); };
const text = (t, scope = "document.body") => `${scope}.innerText.includes(${JSON.stringify(t)})`;
const clickText = (sel, t) => b.run(`(()=>{const e=[...document.querySelectorAll(${JSON.stringify(sel)})].find(x=>x.innerText.includes(${JSON.stringify(t)}));if(!e)throw new Error('no '+${JSON.stringify(t)});e.click();return true})()`);
const row = (name) => `[...document.querySelectorAll('[role=treeitem]')].find(x=>x.querySelector('.map-name')?.innerText===${JSON.stringify(name)})`;
const detail = "(document.querySelector('.map-detail') ?? document.createElement('div'))";
const info2 = JSON.parse(readFileSync(S + "/ui/info2.json", "utf8"));
const main = "(document.querySelector('.map-main') ?? document.createElement('div'))";
try {
  await b.size(1440, 900);
  await b.goto(info.url + "/");
  await b.run(`sessionStorage.setItem('autonomix.owner-token', ${JSON.stringify(token)})`);

  // 1. The detail panel reloads although no record was added.
  await b.goto(info.url + "/nexora-map/" + info.project + "?node=" + info.ids["Printer driver"] + "&tab=work");
  await check("panel reload: the work item is shown", text("Driver attempt", detail));
  const db = new DatabaseSync(info.data + "/autonomix.db");
  db.exec("PRAGMA busy_timeout = 10000");
  db.prepare("UPDATE WorkItem SET Title = 'Renamed behind the map' WHERE Id = ?").run(info.workItem);
  db.close();
  const reloaded = await b.until(text("Renamed behind the map", detail), 40000);
  reloaded ? pass++ : fail++;
  console.log((reloaded ? "PASS " : "FAIL ") + "panel reload: a change with no new record reaches the open panel without a click");

  // 2. An incomplete count with nothing failed.
  await b.goto(info.url + "/nexora-map/" + info2.bad + "?node=" + info2.badModule);
  await check("damaged data: the map still loads and says so", text("Some stored data cannot be read."));
  await check("overview count: says the failed count is unknown", text("failed: unknown", detail));
  await check("overview count: never prints zero for an incomplete count", `${text("tasks verified", detail)} && !${text("at least 0 failed", detail)} && !${text("· 0 failed", detail)}`);
  await check("damaged blocker: it is still there and still blocks", `${text("Still blocking", detail)} && ${text("1 open blocker", row("Damaged module"))}`);

  // 3. A linked node deep in a large product is on screen.
  await b.goto(info.url + "/nexora-map/" + info2.big + "?node=" + info2.deep);
  await check("deep link: the linked task is shown and selected in the tree", `${row("Deep task")}?.getAttribute('aria-selected')==='true' && ${row("Deep task")}.getAttribute('aria-level')==='5'`);
  await check("deep link: branches not on the way stay closed", `${row("Other capability")} && !${row("Other task")}`);
  await b.shot("8-deep-link");

  // 4. The Work tab with a work item that cannot be read.
  await b.goto(info.url + "/nexora-map/" + info2.bad + "?node=" + info2.held + "&tab=work");
  await check("unreadable item: the Work tab names it", `${text(info2.item, detail)} && ${text("cannot be read", detail)}`);
  await check("unreadable item: it does not claim none was linked", `${text("cannot be read", detail)} && !${text("No work item has been linked", detail)}`);
  await b.shot("9-unreadable-item");
  await clickText("[role=tab]", "Evidence");
  await check("unreadable item: its records stay on the Evidence tab", text("work_item_created", detail));

  const writes = b.requests.filter((r) => r.url.includes("/api/") && r.method !== "GET");
  writes.length === 0 ? pass++ : fail++;
  console.log((writes.length === 0 ? "PASS " : "FAIL ") + "only GET requests");
  b.errors.length === 0 ? pass++ : fail++;
  console.log((b.errors.length === 0 ? "PASS " : "FAIL ") + "no script errors", b.errors.slice(0, 3));
} finally {
  console.log(`${pass} passed, ${fail} failed`);
  b.close();
}
