// Records the product tour (every menu, auto-played) as an MP4.
//
//   npm install --no-save puppeteer-core        (once, anywhere on the module path; ffmpeg must be on the PATH)
//   node scripts/record-tour.mjs docs/tour.mp4
//
// AUTONOMIX_URL, AUTONOMIX_TOKEN_FILE and CHROME work as in scripts/screenshots.mjs. The video shows whatever data the
// instance holds, so point it at a demo instance (scripts/demo.sh) if the real one has anything private.
// The token goes only into the browser's sessionStorage, never into a URL or the video.
import puppeteer from "puppeteer-core";
import fs from "fs";

const out = process.argv[2] ?? "docs/tour.mp4";
const base = (process.env.AUTONOMIX_URL ?? "http://127.0.0.1:5199").replace(/\/$/, "");
const token = fs.readFileSync(process.env.AUTONOMIX_TOKEN_FILE ?? "data/owner-token", "utf8").trim();
const chrome = process.env.CHROME ?? "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome";

const b = await puppeteer.launch({ executablePath: chrome, headless: true });
try {
  const p = await b.newPage();
  await p.setViewport({ width: 1440, height: 900 });
  await p.goto(base + "/dashboard", { waitUntil: "domcontentloaded" });
  await p.evaluate((t) => { sessionStorage.setItem("autonomix.owner-token", t); localStorage.setItem("autonomix.tour", "done"); }, token);
  const rec = await p.screencast({ path: out });
  await p.goto(base + "/dashboard?tour=1&autoplay=1", { waitUntil: "networkidle2" });
  await p.waitForSelector(".tour", { timeout: 15000 });
  await p.waitForSelector(".tour", { hidden: true, timeout: 5 * 60 * 1000 }); // the tour closes itself after the last step
  await new Promise((r) => setTimeout(r, 1000));
  await rec.stop();
  console.log("wrote", out);
} finally { await b.close(); }
