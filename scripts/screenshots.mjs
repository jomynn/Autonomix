// Takes a screenshot of every page of a running Autonomix instance, for docs/screenshots.
// Use a demo instance (scripts/demo.sh), never one with real work: the pictures show whatever data is there.
//
//   npm install --no-save puppeteer-core        (once, anywhere on the module path)
//   AUTONOMIX_URL=http://127.0.0.1:5200 AUTONOMIX_TOKEN_FILE=data-demo/owner-token node scripts/screenshots.mjs docs/screenshots
//
// CHROME can point at another Chrome or Chromium binary. The token is read from the file and only placed in the browser's
// sessionStorage, as the sign-in page does; it is never written into a picture or a URL.
import puppeteer from "puppeteer-core";
import fs from "fs";

const out = process.argv[2] ?? "docs/screenshots";
const base = (process.env.AUTONOMIX_URL ?? "http://127.0.0.1:5199").replace(/\/$/, "");
const token = fs.readFileSync(process.env.AUTONOMIX_TOKEN_FILE ?? "data/owner-token", "utf8").trim();
const chrome = process.env.CHROME ?? "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome";
fs.mkdirSync(out, { recursive: true });

const api = async (path) => {
  const r = await fetch(base + "/api" + path, { headers: { Authorization: "Bearer " + token } });
  if (!r.ok) throw new Error(`${path}: ${r.status}`);
  return r.json();
};
// Pick representative records, preferring ones with the most to show.
const items = await api("/work-items");
const item = items.find((w) => w.status === "NeedsWork" && /Duo/.test(w.title)) ?? items[0];
const agents = await api("/agents");
const agent = agents.find((a) => a.role === "Developer") ?? agents[0];
const teams = await api("/teams");
const team = [...teams].sort((a, b) => b.reviewerAgentIds.length - a.reviewerAgentIds.length)[0];
const sessions = await api("/sessions");
const session = sessions.find((s) => /^Dev:/.test(s.title)) ?? sessions[0];
const reviews = await api("/kickoff");
const review = reviews[0];

const shots = [
  ["01-dashboard", "/dashboard"],
  item && ["02-dashboard-work-item", `/dashboard?item=${item.id}`],
  ["03-monitor", "/monitor"],
  ["04-agents", "/agents"],
  agent && ["05-agent-editor", `/agents/${agent.id}`],
  ["06-teams", "/teams"],
  ["07-teams-diagram", "/teams?view=diagram"],
  team && ["08-team-designer", `/teams/${team.id}`],
  ["09-schedules", "/schedules"],
  ["10-mcp-servers", "/mcp-servers"],
  ["11-mcp-gateway", "/mcp-gateway"],
  ["12-agent-wiki", "/agent-wiki"],
  ["13-chat", session ? `/chat/${session.id}` : "/chat"],
  ["14-developer", item ? `/developer/${item.id}` : "/developer"],
  ["15-kickoff", "/kickoff"],
  ["16-kickoff-new", "/kickoff/new"],
  review && ["17-kickoff-review", `/kickoff/${review.id}?q=answered`],
  ["18-approvals", "/approvals"],
  ["19-evidence", "/evidence"],
  ["20-access", "/access"],
  ["21-settings", "/settings"],
].filter(Boolean);

const b = await puppeteer.launch({ executablePath: chrome, headless: true });
try {
  const p = await b.newPage();
  await p.setViewport({ width: 1440, height: 900 });
  const errors = [];
  p.on("pageerror", (e) => errors.push(e.message));
  await p.goto(base + "/", { waitUntil: "domcontentloaded" });
  await p.evaluate((t) => sessionStorage.setItem("autonomix.owner-token", t), token);
  for (const [name, path] of shots) {
    await p.goto(base + path, { waitUntil: "networkidle2" });
    await new Promise((r) => setTimeout(r, 1500));
    await p.screenshot({ path: `${out}/${name}.png` });
    console.log(name.padEnd(26), path);
  }
  // The sign-in page, in a separate context with no token.
  const p2 = await (await b.createBrowserContext()).newPage();
  await p2.setViewport({ width: 1440, height: 900 });
  await p2.goto(base + "/", { waitUntil: "networkidle2" });
  await new Promise((r) => setTimeout(r, 800));
  await p2.screenshot({ path: `${out}/00-sign-in.png` });
  console.log("page errors:", errors.join(" | ") || "none");
} finally {
  await b.close();
}
