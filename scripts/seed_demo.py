"""Fills a running Autonomix with demo data for every menu, by using the real API and the real local model.
Nothing is inserted directly: agents, teams, tasks, approvals, work items, verification and reviews all come from real runs,
so the evidence chain is genuine. Demo items are labelled "Demo". Usage: python3 -I scripts/seed_demo.py URL DATA_DIR REPOS_DIR
Takes several minutes (about ten with qwen2.5:7b). Safe to stop; it will not run twice on the same data."""
import json, os, sys, time, urllib.request, urllib.error

URL, DATA, REPOS = sys.argv[1].rstrip("/"), sys.argv[2], sys.argv[3]
TOKEN = open(os.path.join(DATA, "owner-token")).read().strip()
MODEL = os.environ.get("DEMO_MODEL", "qwen2.5:7b")
log = lambda *a: print(time.strftime("%X"), *a, flush=True)

def call(method, path, body=None, timeout=120):
    req = urllib.request.Request(URL + "/api" + path, method=method, data=json.dumps(body).encode() if body is not None else None,
                                 headers={"Authorization": "Bearer " + TOKEN, "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r: return json.loads(r.read() or b"null")
    except urllib.error.HTTPError as e:
        raise RuntimeError(f"{method} {path} -> {e.code} {e.read().decode()[:200]}")

def wait(fn, seconds, every=3):
    end = time.time() + seconds
    while time.time() < end:
        v = fn()
        if v: return v
        time.sleep(every)
    return None

def task_done(tid, seconds=420):
    return wait(lambda: (lambda t: t if t["status"] not in ("Queued", "Running", "WaitingApproval") else None)(call("GET", "/tasks/" + tid)), seconds)

def pending_for(tid, seconds=240):
    return wait(lambda: next((a for a in call("GET", "/approvals?status=Pending") if a["taskId"] == tid), None), seconds)

def step(name, f):
    log("==", name)
    try: return f()
    except Skip as e: log("   (already done)"); return None
    except Exception as e: log("   !! skipped:", e); return None

# ---------------------------------------------------------------- 0. ready?
if not wait(lambda: call("GET", "/agents"), 60, 2): sys.exit("API not reachable")
agents = {a["name"]: a for a in call("GET", "/agents")}
RESUME = "Researcher" in agents
if RESUME: log("resuming: existing demo data is kept, only missing parts are created")
log("ollama:", call("GET", "/status")["ollama"]["reachable"], "| model:", MODEL)

# ---------------------------------------------------------------- 1. agents
def mk_agent(name, role, instr, tools, approval=(), profiles=(), model=MODEL, it=12, tc=40, dur=600):
    if name in agents: return agents[name]
    a = call("POST", "/agents", {"name": name, "role": role, "model": model, "instructions": instr,
        "grants": {"tools": list(tools), "runProfiles": list(profiles), "approvalRequired": list(approval)},
        "maxIterations": it, "maxToolCalls": tc, "maxDurationSeconds": dur, "toolTimeoutSeconds": 60})
    agents[name] = a; return a

step("agents", lambda: [
    mk_agent("Researcher", "General", "You answer questions about the files in the workspace. Read before you answer and quote what you found. You can only read.",
             ["list_files", "read_file", "search_files"]),
    mk_agent("Doc Writer", "General", "You write short documents into the workspace. Writing a file needs the Owner's approval, so make the content final before you ask.",
             ["list_files", "read_file", "write_file"], approval=["write_file"]),
    mk_agent("Reviewer-Strict", "Reviewer", "You are a strict reviewer. Fail anything that is not clearly correct, minimal and covered by the platform's verification. Finish by calling submit_review once.",
             ["list_files", "read_file", "search_files", "get_diff", "get_verification", "submit_review"], it=14, tc=40, dur=600),
])
agents = {a["name"]: a for a in call("GET", "/agents")}

# ---------------------------------------------------------------- 2. teams
_have_teams = {t["name"] for t in call("GET", "/teams")}
step("teams", lambda: [
    call("POST", "/teams", {"name": "Solo", "description": "Demo: one developer, one reviewer.", "developerAgentId": agents["Developer"]["id"], "reviewerAgentIds": [agents["Reviewer"]["id"]]}) if "Solo" not in _have_teams else None,
    call("POST", "/teams", {"name": "Duo", "description": "Demo: one developer, two reviewers in order (same model, so the UI shows its independence warning).",
                            "developerAgentId": agents["Developer"]["id"], "reviewerAgentIds": [agents["Reviewer"]["id"], agents["Reviewer-Strict"]["id"]]}) if "Duo" not in _have_teams else None,
])
teams = {t["name"]: t for t in call("GET", "/teams")}

# ---------------------------------------------------------------- 3. sandbox with sample files (Chat / Artifacts)
ws = next((w for w in call("GET", "/workspaces") if w["name"] == "demo-notes"), None) or call("POST", "/workspaces", {"name": "demo-notes"})
FILES = {
 "README.md": "# Demo notes\n\nSample files for the Autonomix demo. The agents read these and write new documents next to them.\n",
 "meeting-notes.md": "# Weekly sync\n\n- Release 0.3 slips one week: the payment tests are flaky.\n- Decision: pin the base image before the next release.\n- Maria owns the migration plan; draft due Friday.\n- Open question: do we keep the legacy export?\n",
 "todo.txt": "[ ] pin base image\n[ ] write migration plan\n[x] fix flaky login test\n[ ] decide on legacy export\n",
 "sales.csv": "month,units,revenue\nJan,120,2400\nFeb,150,3000\nMar,90,1800\nApr,210,4200\n",
}
for n, t in FILES.items():
    if not os.path.exists(os.path.join(ws["rootPath"], n)): open(os.path.join(ws["rootPath"], n), "w").write(t)
log("sandbox", ws["name"], "with", len(FILES), "files")

_ran = {t["prompt"] for t in call("GET", "/tasks?take=200")}
class Skip(Exception): pass
def chat(agent, prompt, writes=False):
    if prompt in _ran: raise Skip("already done")
    return call("POST", "/tasks", {"agentId": agents[agent]["id"], "workspaceId": ws["id"], "prompt": prompt, "writeRoots": ["."] if writes else []})

# ---------------------------------------------------------------- 4. chats + approvals (history: answered, approved, rejected)
step("chat: researcher reads files", lambda: task_done(chat("Researcher", "List the files in the workspace, then read meeting-notes.md and give me its decisions as three short bullet points.")["id"]))
step("chat: researcher on the csv", lambda: task_done(chat("Researcher", "Read sales.csv and tell me which month had the highest revenue and what that revenue was.")["id"]))

def approve_flow(prompt, approve):
    t = chat("Doc Writer", prompt, writes=True)
    ap = pending_for(t["id"])
    if not ap: raise RuntimeError("no approval was requested")
    log("   approval requested:", ap["tool"], ap["argsJson"][:80].replace("\n", " "))
    call("POST", f"/approvals/{ap['id']}/decide", {"approve": approve})
    return task_done(t["id"])
step("chat: writer, approved", lambda: approve_flow("Create summary.md with a three-bullet summary of meeting-notes.md. Read it first.", True))
step("chat: writer, rejected", lambda: approve_flow("Create secret-plan.md describing a plan to delete the legacy export. Keep it to two lines.", False))

# ---------------------------------------------------------------- 5. developer plane (real git worktrees, real container verification)
repo = os.path.join(REPOS, "calc-demo")
if not os.path.exists(repo):
    import subprocess; subprocess.run([os.path.join(os.path.dirname(os.path.abspath(__file__)), "make-disposable-repo.sh"), REPOS, "calc-demo"], check=True, capture_output=True)
prof = call("GET", "/settings")["runProfiles"][0]["id"]
project = step("project", lambda: next((p for p in call("GET", "/projects") if p["name"] == "calc-demo"), None) or call("POST", "/projects", {"name": "calc-demo", "repoPath": repo, "baseRef": "main", "verifyProfile": prof}))
FIX = "The add() function in src/calc.py returns the wrong result. Fix it so the tests in tests/ pass. Do not change the tests."

def work_item(title, prompt, roots, team=None):
    old = next((w for w in call("GET", "/work-items") if w["title"] == title), None)
    if old: return old
    wi = call("POST", "/work-items", {"projectId": project["id"], "title": title, "prompt": prompt, "writeRoots": roots, "teamId": teams[team]["id"] if team else None})
    return wi
def run_item(wi, seconds=600):
    if wi["status"] not in ("Created", "Failed", "NeedsWork") or (wi["status"] != "Created" and wi.get("ownerDecision")):
        log("   (already", wi["status"] + ")"); return wi
    call("POST", f"/work-items/{wi['id']}/start")
    got = wait(lambda: (lambda w: w if w["status"] in ("ReadyForOwner", "NeedsWork", "Failed") else None)(call("GET", "/work-items/" + wi["id"])), seconds, 4)
    log("   ->", got["status"] if got else "timed out", "|", (got or {}).get("note", ""))
    return got

if project:
    a = step("work item 1: Solo team, then Owner accepts", lambda: work_item("Demo: fix add() (Solo, accepted)", FIX, ["src"], "Solo"))
    if a:
        r = run_item(a)
        if r and r["status"] == "ReadyForOwner" and not r.get("ownerDecision"): call("POST", f"/work-items/{a['id']}/owner-decision", {"accept": True, "note": "Demo: looks right, merged by hand later."})
    b = step("work item 2: Duo team, left waiting for you", lambda: work_item("Demo: fix add() (Duo, waiting for Owner)", FIX, ["src"], "Duo"))
    if b: step("   running", lambda: run_item(b, 900))
    c = step("work item 3: writes only allowed in docs/ (policy refuses src)", lambda: work_item("Demo: fix add() but only docs/ is writable", FIX, ["docs"], "Solo"))
    if c: step("   running", lambda: run_item(c))
    step("work item 4: created, not started", lambda: work_item("Demo: add multiply() with a test", "Add a multiply(a, b) function to src/calc.py and a test for it in tests/test_calc.py.", ["src", "tests"], "Solo"))

# ---------------------------------------------------------------- 6. leave one approval waiting for the Owner (Approvals page + nav badge)
def waiting():
    t = chat("Doc Writer", "Create action-items.md listing the open actions from todo.txt as a checklist. Read todo.txt first.", writes=True)
    ap = pending_for(t["id"]); log("   waiting for YOUR decision:", ap["tool"] if ap else "none requested")
step("approval left pending for you", waiting)
log("== demo data ready. Note: the queue runs one task at a time, so tasks you start now wait until you decide that approval.")

open(os.path.join(DATA, "seeded"), "w").write(time.strftime("%c"))
