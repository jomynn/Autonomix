#!/usr/bin/env python3
"""WP0 spike: can the installed local Ollama models drive a tool loop well enough?

Tools act on an in-memory file set; nothing on disk is touched and nothing runs.
Pass criteria per trial:
  single : exactly one native tool call, read_file(path="calc.py")
  fix    : within 8 turns the model repairs the bug using replace_in_file or write_file
A model is "go" when both pass in at least 2 of 3 trials.
"""
import json
import sys
import time
import urllib.request

URL = "http://127.0.0.1:11434"
BUGGY = 'def add(a, b):\n    return a - b\n\n\ndef double(a):\n    return a * 2\n'
TRIALS = 3


def fn(name, desc, props):
    return {"type": "function", "function": {"name": name, "description": desc, "parameters": {
        "type": "object", "properties": {k: {"type": "string", "description": v} for k, v in props.items()},
        "required": list(props)}}}


TOOLS = [
    fn("list_files", "List files in the workspace.", {"path": "Directory, use . for the root"}),
    fn("read_file", "Read a file.", {"path": "File path relative to the workspace"}),
    fn("replace_in_file", "Replace one exact piece of text in a file.",
       {"path": "File path", "old_text": "Exact text to replace", "new_text": "Replacement text"}),
    fn("write_file", "Overwrite a file.", {"path": "File path", "content": "Full new content"}),
]


def chat(model, messages):
    body = json.dumps({"model": model, "messages": messages, "tools": TOOLS, "stream": False,
                       "options": {"temperature": 0, "num_ctx": 8192, "seed": chat.seed}}).encode()
    req = urllib.request.Request(URL + "/api/chat", body, {"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=600) as r:
        return json.load(r)["message"]


def run_tool(files, name, args):
    p = str(args.get("path", "")).removeprefix("./")
    if name == "list_files":
        return "\n".join(files)
    if p not in files and name != "write_file":
        return f"error: no such file: {p}"
    if name == "read_file":
        return files[p]
    if name == "replace_in_file":
        old = args.get("old_text", "")
        if files[p].count(old) != 1:
            return "error: old_text must occur exactly once"
        files[p] = files[p].replace(old, args.get("new_text", ""))
        return "ok"
    if name == "write_file":
        files[p] = str(args.get("content", ""))
        return "ok"
    return f"error: unknown tool {name}"


def fixed(src):
    # Model-written code is never executed: check the source text only.
    return "return a + b" in src and "return a * 2" in src


def single(model):
    m = chat(model, [{"role": "user", "content": "Read the file calc.py using the tools."}])
    calls = m.get("tool_calls") or []
    ok = len(calls) == 1 and calls[0]["function"]["name"] == "read_file" \
        and calls[0]["function"]["arguments"].get("path", "").removeprefix("./") == "calc.py"
    return ok, "" if ok else (m.get("content") or json.dumps(calls))[:160]


def fix(model):
    files = {"calc.py": BUGGY}
    msgs = [{"role": "system", "content": "You are a coding agent. Use the tools to inspect and change files. "
             "When the task is finished, reply with a short report and no tool call."},
            {"role": "user", "content": "The add function in calc.py returns the wrong result. Fix it. Change nothing else."}]
    used = []
    for _ in range(8):
        m = chat(model, msgs)
        msgs.append(m)
        calls = m.get("tool_calls") or []
        if not calls:
            break
        for c in calls:
            name, args = c["function"]["name"], c["function"]["arguments"]
            used.append(name)
            msgs.append({"role": "tool", "tool_name": name, "content": run_tool(files, name, args)})
    ok = fixed(files["calc.py"])
    return ok, ",".join(used) if used else (m.get("content") or "")[:160]


def main():
    models = sys.argv[1:]
    results = []
    for model in models:
        row = {"model": model, "trials": []}
        for t in range(TRIALS):
            chat.seed = 100 + t
            for name, test in (("single", single), ("fix", fix)):
                start = time.time()
                try:
                    ok, note = test(model)
                except Exception as e:  # report, do not hide
                    ok, note = False, f"error: {e}"
                row["trials"].append({"trial": t, "test": name, "ok": ok, "seconds": round(time.time() - start, 1), "note": note})
                print(json.dumps({"model": model, **row["trials"][-1]}), flush=True)
        passes = {n: sum(x["ok"] for x in row["trials"] if x["test"] == n) for n in ("single", "fix")}
        row["passes"] = passes
        row["go"] = all(v >= 2 for v in passes.values())
        results.append(row)
        print(f"== {model}: single {passes['single']}/{TRIALS}, fix {passes['fix']}/{TRIALS}, {'GO' if row['go'] else 'NO-GO'}", flush=True)
    json.dump(results, open(__file__.replace("spike.py", "results.json"), "w"), indent=2)


if __name__ == "__main__":
    main()
