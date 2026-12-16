import { readFileSync } from "node:fs";
import { S, open } from "./cdp.mjs";
const info = JSON.parse(readFileSync(S + "/perf/info.json", "utf8"));
const token = readFileSync(info.data + "/owner-token", "utf8").trim();
const b = await open();
try {
  await b.size(1440, 900);
  await b.goto(info.url + "/");
  await b.run(`sessionStorage.setItem('autonomix.owner-token', ${JSON.stringify(token)})`);
  const times = [];
  for (let i = 0; i < 5; i++) {
    await b.goto("about:blank");
    const t = Date.now();
    await b.send("Page.navigate", { url: info.url + "/nexora-map" });
    if (!(await b.until("document.querySelectorAll('[role=treeitem]').length > 0"))) throw new Error("no tree");
    times.push(Date.now() - t);
  }
  console.log("page to tree, ms:", times.join(", "), "| rows shown at first:", await b.run("document.querySelectorAll('[role=treeitem]').length"));
  const expand = await b.run(`(async()=>{const t=performance.now();let n=0;for(;;){const x=document.querySelector('[role=treeitem][aria-expanded=false] .map-twist');if(!x||n>200)break;x.click();n++;await new Promise(r=>setTimeout(r));}return {clicks:n,ms:Math.round(performance.now()-t),rows:document.querySelectorAll('[role=treeitem]').length}})()`);
  console.log("expanding everything:", JSON.stringify(expand));
  let t = Date.now();
  await b.run(`[...document.querySelectorAll('.map-tabs a')].find(a=>a.innerText==='Dependencies').click()`);
  await b.until("document.querySelectorAll('.map-box').length > 0");
  console.log("dependency view of 600 links, ms:", Date.now() - t, "boxes:", await b.run("document.querySelectorAll('.map-box').length"));
  console.log("script errors:", b.errors.length);
} finally { b.close(); }
