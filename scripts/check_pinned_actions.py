#!/usr/bin/env python3
"""Fails if a workflow uses an action that is not pinned to a full commit SHA, grants more than read access at the top level,
uses pull_request_target, or reads a secret other than GITHUB_TOKEN. Usage: check_pinned_actions.py [--self-test]"""
import glob, os, re, subprocess, sys

def check(name, text):
    problems = []
    for n, line in enumerate(text.splitlines(), 1):
        code = line.split("#", 1)[0]
        m = re.search(r"\buses:\s*(\S+)", code)
        if m:
            ref = m.group(1).strip("'\"")
            if ref.startswith("./") or re.fullmatch(r"docker://\S+@sha256:[0-9a-f]{64}", ref):
                continue
            if not re.fullmatch(r"[\w.-]+/[\w./-]+@[0-9a-f]{40}", ref):
                problems.append(f"{name}:{n}: action not pinned to a 40-character commit SHA: {ref}")
        if re.search(r"\bpull_request_target\b", code):
            problems.append(f"{name}:{n}: pull_request_target is not allowed")
        for s in re.findall(r"secrets\.([A-Za-z0-9_]+)", code):
            if s != "GITHUB_TOKEN":
                problems.append(f"{name}:{n}: secret {s} is used; only GITHUB_TOKEN is allowed")
    perms = re.search(r"(?m)^permissions:[ \t]*(.*)$", text)
    if not perms:
        problems.append(f"{name}: no top-level permissions block")
    else:
        block = re.search(r"(?m)^permissions:[^\n]*\n((?:[ \t]+\S.*\n?)*)", text)
        body = block.group(1) if block else ""
        if perms.group(1).strip() or re.search(r":\s*write\b", body) or not body.strip():
            problems.append(f"{name}: top-level permissions must be an explicit read-only block")
    return problems

def self_test():
    good = "permissions:\n  contents: read\njobs:\n  a:\n    steps:\n      - uses: actions/checkout@" + "a" * 40 + " # v1\n"
    assert check("g", good) == []
    cases = {
        "tag": good.replace("a" * 40, "v4"),
        "short sha": good.replace("a" * 40, "a" * 39),
        "write": good.replace("contents: read", "contents: write"),
        "no permissions": good.replace("permissions:\n  contents: read\n", ""),
        "write-all": good.replace("permissions:\n  contents: read\n", "permissions: write-all\n"),
        "target": good + "on: pull_request_target\n",
        "secret": good + "      - run: echo ${{ secrets.MY_KEY }}\n",
    }
    for k, v in cases.items():
        assert check(k, v), f"case '{k}' was not detected"
    print("self-test: good file passes, 7 bad variants are each detected")

if __name__ == "__main__":
    if "--self-test" in sys.argv:
        self_test(); sys.exit(0)
    root = subprocess.check_output(["git", "rev-parse", "--show-toplevel"], text=True).strip()
    files = sorted(glob.glob(os.path.join(root, ".github", "workflows", "*.y*ml")))
    probs = []
    for f in files:
        probs += check(os.path.relpath(f, root), open(f).read())
    for p in probs: print(p)
    print(f"{len(files)} workflow file(s), {len(probs)} problem(s)")
    sys.exit(1 if probs else 0)
