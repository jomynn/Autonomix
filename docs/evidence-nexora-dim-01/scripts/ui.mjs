import { readFileSync } from "node:fs";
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
try {
  await b.size(1440, 900);
  await b.goto(info.url + "/");
  await b.run(`sessionStorage.setItem('autonomix.owner-token', ${JSON.stringify(token)})`);
  await b.goto(info.url + "/nexora-map");
  await check("the menu has NEXORA Map and keeps the Autonomix brand", `${text("NEXORA Map", "document.querySelector('nav')")} && document.querySelector('.brand').innerText.includes('Autonomix')`);
  await check("the page says it makes no changes", text("This page makes no changes. Your sign-in keeps its normal permissions."));
  await check("the tree shows all eleven nodes", "document.querySelectorAll('[role=treeitem]').length === 11");
  await check("five levels are shown, with the product's level names", `${row("Print layout")}.getAttribute('aria-level')==='5' && ${text("Capability", row("Registration"))} && ${text("Feature", row("Barcode intake"))} && ${text("SubFeature", row("Label printing"))}`);
  await check("failed descendants show on every ancestor, blocked parent included", `['Equipment','Registration','Barcode intake','Label printing'].every(n=>[...document.querySelectorAll('[role=treeitem]')].find(x=>x.querySelector('.map-name').innerText===n).innerText.includes('1 failed'))`);
  await check("the tree is visible without scrolling the page", `document.querySelector('[role=treeitem]').getBoundingClientRect().top < window.innerHeight/2 && document.querySelector('.map-tabs').getBoundingClientRect().height < 60`);
  await check("a failed task under a blocked parent still says its run failed", text("run failed", row("Printer driver")));
  await b.shot("1-tree");

  await b.run(`${row("Registration")}.click()`);
  await check("selecting a node opens its details", text("Which label stock is used?", detail));
  await check("the address holds the selection", `location.search.includes(${JSON.stringify(info.ids.Registration)})`);
  await b.run(`${row("Scan endpoint")}.click()`);
  await check("an attested completion is labelled as not compared", text("Content not compared", detail));
  await check("done-but-unverified is said to unlock nothing", text("what depends on it stays locked", detail));
  await b.shot("2-attested");
  await b.run(`${row("Print layout")}.click()`);
  await check("a verified completion says it was not rechecked", `${text("Verified at merge, on", detail)} && ${text("Not rechecked since.", detail)}`);
  await b.run(`${row("Monthly report")}.click()`);
  await check("a dependent of attested work shows what it waits for", text("done without verification", detail));
  await clickText("[role=tab]", "Impact");
  await check("impact lists what is held up", `${text("Held up elsewhere through dependencies (1)", detail)} && ${text("Export", detail)}`);
  await b.run("history.back()");
  await check("Back returns to the previous node", `location.search.includes(${JSON.stringify(info.ids["Print layout"])}) && ${text("Verified at merge", detail)}`);
  await b.run(`${row("Printer driver")}.click()`);
  await clickText("[role=tab]", "Work and agents");
  await check("work items are listed with a warning on the way out", `${text("Driver attempt", detail)} && ${text("Leaves the read-only map: that page can make changes.", detail)}`);
  await b.shot("3-work");
  await clickText("[role=tab]", "Evidence");
  await check("evidence shows the chain result and how records are tied", `${text("intact over", detail)} && ${text("work_item_created", detail)} && ${text("Chain", detail)}`);
  await b.shot("4-evidence");
  await clickText("[role=tab]", "Work and agents");
  await b.until(`[...document.querySelectorAll('.map-detail a')].some(a=>a.innerText.includes('Open work item'))`);
  await clickText(".map-detail a", "Open work item");
  await check("the link leads to the Developer page", `location.pathname === '/developer/${info.workItem}'`);
  await b.run("history.back()");
  await check("Back returns to the same map view", `location.pathname.startsWith('/nexora-map/') && location.search.includes('tab=work') && ${text("Driver attempt", detail)}`);

  await clickText(".map-tabs a", "Modules and features");
  await check("the explorer lists modules with progress", `${text("Equipment", "(document.querySelector('.map-main') ?? document.createElement('div'))")} && ${text("tasks verified", "(document.querySelector('.map-main') ?? document.createElement('div'))")}`);
  await clickText(".map-main button", "Capabilities (1)");
  await check("the explorer switches level", text("Registration", "(document.querySelector('.map-main table') ?? document.createElement('div'))"));
  await b.shot("5-explorer");
  await clickText(".map-tabs a", "Dependencies");
  await b.run(`const s=[...document.querySelectorAll('.map-main button')].find(x=>x.innerText==='Show all'); s && s.click()`);
  await check("the dependency drawing shows every linked node", "document.querySelectorAll('.map-box').length === 5 && document.querySelectorAll('.map-graph path[marker-end]').length === 3");
  await check("unsatisfied links are dashed", "document.querySelectorAll('.map-graph path[stroke-dasharray]').length === 2");
  await b.shot("6-dependencies");

  await clickText(".map-tabs a", "Product tree");
  await b.run(`(()=>{const i=document.querySelector('[aria-label="Filter by name"]');Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(i,'driver');i.dispatchEvent(new Event('input',{bubbles:true}))})()`);
  await check("the filter keeps matches with their parents", "document.querySelectorAll('[role=treeitem]').length === 5");
  await b.run(`(()=>{const i=document.querySelector('[aria-label="Filter by name"]');Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(i,'');i.dispatchEvent(new Event('input',{bubbles:true}))})()`);
  await b.until("document.querySelectorAll('[role=treeitem]').length === 11");
  await b.run(`document.querySelector('[role=treeitem][tabindex="0"]').focus()`);
  const key = async (k, code) => { for (const type of ["keyDown", "keyUp"]) await b.send("Input.dispatchKeyEvent", { type, key: k, code: k, windowsVirtualKeyCode: code }); };
  const before = await b.run("document.activeElement.innerText");
  await key("ArrowDown", 40);
  await check("arrow keys move through the tree", `document.activeElement.getAttribute('role')==='treeitem' && document.activeElement.innerText !== ${JSON.stringify(before)}`);
  await key("Enter", 13);
  await check("Enter selects the focused node", "document.activeElement.getAttribute('aria-selected')==='true'");

  await b.size(420, 900);
  await check("narrow screens stack without sideways page scrolling", "document.documentElement.scrollWidth <= window.innerWidth + 1");
  await b.shot("7-narrow");
  await b.size(1440, 900);
  await b.goto(info.url + "/nexora-map/nothing");
  await check("an unknown product shows an error with a way to retry", `${text("unknown project")} && ${text("Try again")}`);
  await b.goto(info.url + "/dashboard");
  await check("the dashboard is unchanged in name", "document.title === 'Dashboard · Autonomix'");

  const api = b.requests.filter((r) => r.url.includes("/api/"));
  const writes = api.filter((r) => r.method !== "GET");
  writes.length === 0 ? pass++ : fail++;
  console.log((writes.length === 0 ? "PASS " : "FAIL ") + `all ${api.length} API requests made while using the map were GET`);
  const expected = b.errors.filter((e) => !/400 \(Bad Request\)/.test(e));
  expected.length === 0 ? pass++ : fail++;
  console.log((expected.length === 0 ? "PASS " : "FAIL ") + "no script errors", expected.slice(0, 3));
} finally {
  console.log(`${pass} passed, ${fail} failed`);
  b.close();
}
