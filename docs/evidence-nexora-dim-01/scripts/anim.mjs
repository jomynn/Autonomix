import { readFileSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";
import { S, open } from "./cdp.mjs";
const info = JSON.parse(readFileSync(S + "/ui/info.json", "utf8"));
const token = readFileSync(info.data + "/owner-token", "utf8").trim();   // throwaway instance; never printed
const db = new DatabaseSync(info.data + "/autonomix.db");
db.prepare("UPDATE WorkItem SET Status = 'Developing' WHERE Id = ?").run(info.workItem);
db.close();
const b = await open();
let pass = 0, fail = 0;
const check = async (name, e) => { const ok = await b.until(e, 8000); ok ? pass++ : fail++; console.log((ok ? "PASS " : "FAIL ") + name); };
const names = "[...document.querySelectorAll('[role=treeitem].running .map-name')].map(x=>x.innerText).join()";
try {
  await b.size(1440, 900);
  await b.goto(info.url + "/");
  await b.run(`sessionStorage.setItem('autonomix.owner-token', ${JSON.stringify(token)})`);
  await b.goto(info.url + "/nexora-map");
  await check("tree: only the running task and its parents move", `${names} === 'Equipment,Registration,Barcode intake,Label printing,Printer driver'`);
  await check("tree: the dot is animated", "getComputedStyle(document.querySelector('.map-run')).animationName === 'map-pulse'");
  await check("tree: a quiet row has no animation", "getComputedStyle(document.querySelector('[role=treeitem]:not(.running)')).animationName === 'none'");
  const box = await b.run("(()=>{const r=document.querySelector('[role=treeitem].running').getBoundingClientRect();return {x:r.x+20,y:r.y+r.height/2}})()");
  await b.send("Input.dispatchMouseEvent", { type: "mouseMoved", x: box.x, y: box.y });
  await check("tree: hovering brings the movement forward", "getComputedStyle(document.querySelector('[role=treeitem].running')).animationDuration === '1.1s'");
  await b.shot("10-running-tree");
  await b.send("Emulation.setEmulatedMedia", { features: [{ name: "prefers-reduced-motion", value: "reduce" }] });
  await check("reduced motion: nothing moves, the dot stays", "getComputedStyle(document.querySelector('.map-run')).animationName === 'none' && document.querySelector('.map-run').offsetWidth === 8");
  b.errors.length === 0 ? pass++ : fail++;
  console.log((b.errors.length === 0 ? "PASS " : "FAIL ") + "no script errors", b.errors.slice(0, 3));
} finally {
  console.log(`${pass} passed, ${fail} failed`);
  b.close();
}
