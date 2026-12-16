// A minimal Chrome DevTools client on Node's built-in WebSocket: no packages.
import { spawn } from "node:child_process";
import { readFileSync, writeFileSync, existsSync, rmSync } from "node:fs";
export const S = "/private/tmp/claude-501/s/169521256382/scratchpad";
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

export async function open() {
  const dir = S + "/e2e/chrome";
  rmSync(dir, { recursive: true, force: true });
  const chrome = spawn("/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
    ["--headless=new", "--remote-debugging-port=0", "--user-data-dir=" + dir, "--no-first-run", "--disable-gpu", "about:blank"], { stdio: "ignore" });
  for (let i = 0; i < 100 && !existsSync(dir + "/DevToolsActivePort"); i++) await sleep(100);
  const port = readFileSync(dir + "/DevToolsActivePort", "utf8").split("\n")[0];
  const target = (await (await fetch(`http://127.0.0.1:${port}/json/list`)).json()).find((t) => t.type === "page");
  const ws = new WebSocket(target.webSocketDebuggerUrl);
  await new Promise((r) => (ws.onopen = r));
  let id = 0; const waiting = new Map(); const errors = []; const requests = [];
  ws.onmessage = (m) => {
    const d = JSON.parse(m.data);
    if (d.id) waiting.get(d.id)?.(d);
    else if (d.method === "Runtime.exceptionThrown") errors.push(d.params.exceptionDetails.exception?.description ?? d.params.exceptionDetails.text);
    else if (d.method === "Runtime.consoleAPICalled" && d.params.type === "error") errors.push(d.params.args.map((a) => a.value ?? a.description).join(" "));
    else if (d.method === "Network.requestWillBeSent") requests.push({ method: d.params.request.method, url: d.params.request.url });
  };
  const send = (method, params = {}) => new Promise((r, x) => { const n = ++id; waiting.set(n, (d) => (d.error ? x(new Error(d.error.message)) : r(d.result))); ws.send(JSON.stringify({ id: n, method, params })); });
  await send("Runtime.enable"); await send("Page.enable"); await send("Network.enable");
  const run = async (expression) => {
    const r = await send("Runtime.evaluate", { expression, awaitPromise: true, returnByValue: true });
    if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description ?? r.exceptionDetails.text);
    return r.result.value;
  };
  const until = async (expression, ms = 15000) => { const end = Date.now() + ms; while (Date.now() < end) { if (await run(expression)) return true; await sleep(100); } return false; };
  return {
    errors, requests, send, run, until, sleep,
    goto: async (url) => { await send("Page.navigate", { url }); await until("document.readyState === 'complete'"); },
    size: (width, height) => send("Emulation.setDeviceMetricsOverride", { width, height, deviceScaleFactor: 1, mobile: false }),
    shot: async (name) => writeFileSync(`${S}/e2e/${name}.png`, Buffer.from((await send("Page.captureScreenshot", { format: "png" })).data, "base64")),
    close: () => { ws.close(); chrome.kill(); },
  };
}
