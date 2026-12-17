#!/usr/bin/env python3
"""Scans every file git tracks, as bytes, for things that must not be committed: local paths, e-mail addresses, private keys and tokens.
Also reads every text column of every committed SQLite database through SQLite, so a value is found however the file stores it.

Usage: python3 scripts/privacy_scan.py [--list-allowed]
Exit code 1 if anything is found that is not on the allow list (scripts/privacy_allowlist.json). Every allow-list entry needs a reason; an
entry that matches nothing is an error, so the list cannot grow stale. Prints file, line and the kind of finding, never the whole match for
secrets (only the first 6 characters)."""
import fnmatch, json, os, re, sqlite3, subprocess, sys, tempfile

ROOT = subprocess.check_output(["git", "rev-parse", "--show-toplevel"], text=True).strip()
ALLOW = os.path.join(ROOT, "scripts", "privacy_allowlist.json")

PATTERNS = [
    ("home path (macOS)", rb"/Users/[A-Za-z0-9._-]+"),
    ("home path (Linux)", rb"/home/[A-Za-z0-9._-]+"),
    ("home path (Windows)", rb"[A-Za-z]:\\Users\\[A-Za-z0-9._-]+"),
    ("session scratch path", rb"/(?:private/)?tmp/claude-[A-Za-z0-9._/-]*"),
    ("volume path", rb"/Volumes/[A-Za-z0-9._ -]+"),
    ("e-mail address", rb"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}"),
    ("private key", rb"-----BEGIN (?:RSA |EC |DSA |OPENSSH |PGP |ENCRYPTED )?PRIVATE KEY"),
    ("GitHub token", rb"\b(?:gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{22,})"),
    ("OpenAI-style key", rb"\bsk-(?:proj-|live-|ant-)?[A-Za-z0-9_-]{20,}"),
    ("AWS access key", rb"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b"),
    ("Slack token", rb"\bxox[abposr]-[A-Za-z0-9-]{10,}"),
    ("Autonomix token", rb"\bamx_pat_[0-9a-f]{48}\b"),
]
SECRET_KINDS = {"private key", "GitHub token", "OpenAI-style key", "AWS access key", "Slack token", "Autonomix token"}


# The scanner and its allow list hold the patterns and the self-test samples on purpose; they are the only files not scanned.
SELF = {"scripts/privacy_scan.py", "scripts/privacy_allowlist.json"}


def tracked():
    out = subprocess.check_output(["git", "ls-files", "-z"], cwd=ROOT)
    return [p.decode() for p in out.split(b"\0") if p and p.decode() not in SELF]


def scan_bytes(path, data, origin):
    found = []
    for kind, rx in PATTERNS:
        for m in re.finditer(rx, data):
            line = data.count(b"\n", 0, m.start()) + 1
            text = m.group(0).decode("utf-8", "replace")
            found.append((path, origin, line, kind, text))
    return found


COLUMNS_READ = [0, 0]


def scan_sqlite(path, data):
    found = []
    COLUMNS_READ[0] += 1
    with tempfile.NamedTemporaryFile(suffix=".db", delete=False) as t:
        t.write(data)
        tmp = t.name
    try:
        con = sqlite3.connect(f"file:{tmp}?mode=ro", uri=True)
        con.text_factory = lambda b: b.decode("utf-8", "replace")
        for (table,) in con.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'").fetchall():
            cols = [c[1] for c in con.execute(f'PRAGMA table_info("{table}")')]
            for col in cols:
                COLUMNS_READ[1] += 1
                for (v,) in con.execute(f'SELECT "{col}" FROM "{table}" WHERE typeof("{col}") IN (\'text\',\'blob\')'):
                    b = v if isinstance(v, bytes) else str(v).encode("utf-8", "replace")
                    found += scan_bytes(path, b, f"sqlite {table}.{col}")
        con.close()
    finally:
        os.unlink(tmp)
    return found


def self_test():
    """Proves the scanner finds each kind, in plain bytes and inside a SQLite text column, so a green run means something."""
    samples = {
        "home path (macOS)": b"x /Users/someone/y", "home path (Linux)": b"/home/someone/y", "home path (Windows)": rb"C:\Users\someone\y",
        "volume path": b"/Volumes/Disk/y", "session scratch path": b"/private/tmp/claude-501/s/1/scratchpad", "e-mail address": b"a.b@example.com",
        "private key": b"-----BEGIN OPENSSH PRIVATE KEY-----", "GitHub token": b"ghp_" + b"a" * 36, "OpenAI-style key": b"sk-" + b"a" * 24,
        "AWS access key": b"AKIA" + b"A" * 16, "Slack token": b"xoxb-1234567890-abc", "Autonomix token": b"amx_pat_" + b"0" * 48,
    }
    for kind, data in samples.items():
        if not any(h[3] == kind for h in scan_bytes("s", data, "bytes")):
            sys.exit(f"self-test: {kind} not found in plain bytes")
    with tempfile.NamedTemporaryFile(suffix=".db", delete=False) as t:
        name = t.name
    con = sqlite3.connect(name)
    con.execute("CREATE TABLE T (A TEXT, B BLOB)")
    con.execute("INSERT INTO T VALUES (?, ?)", ("write to a.b@example.com", b"/Users/someone/x"))
    con.commit(); con.close()
    kinds = {h[3] for h in scan_sqlite("fixture", open(name, "rb").read())}
    os.unlink(name)
    if not {"e-mail address", "home path (macOS)"} <= kinds:
        sys.exit(f"self-test: the SQLite columns were not read ({kinds})")
    print(f"self-test passed: {len(samples)} kinds found in bytes, text and blob columns found through SQLite")


def main():
    if "--self-test" in sys.argv:
        return self_test()
    allow = json.load(open(ALLOW)) if os.path.exists(ALLOW) else []
    for e in allow:
        for k in ("file", "kind", "text", "reason"):
            if not e.get(k, "").strip():
                sys.exit(f"allow-list entry without {k}: {e}")
    used = [0] * len(allow)
    bad, allowed = [], []
    for path in tracked():
        full = os.path.join(ROOT, path)
        if not os.path.isfile(full) or os.path.islink(full):
            continue
        data = open(full, "rb").read()
        hits = scan_bytes(path, data, "bytes")
        if data[:16] == b"SQLite format 3\0":
            hits += scan_sqlite(path, data)
        for h in hits:
            idx = next((i for i, e in enumerate(allow) if fnmatch.fnmatch(h[0], e["file"]) and e["kind"] == h[3] and re.fullmatch(e["text"], h[4])), None)
            if idx is None:
                bad.append(h)
            else:
                used[idx] += 1
                allowed.append((h, allow[idx]["reason"]))
    stale = [e for e, n in zip(allow, used) if n == 0]
    if "--list-allowed" in sys.argv:
        for h, why in allowed:
            print(f"allowed  {h[0]}:{h[2]} [{h[3]}] {h[4] if h[3] not in SECRET_KINDS else h[4][:6] + '...'}  because {why}")
    for h in bad:
        shown = h[4][:6] + "..." if h[3] in SECRET_KINDS else h[4]
        print(f"FOUND    {h[0]}:{h[2]} ({h[1]}) [{h[3]}] {shown}")
    for e in stale:
        print(f"STALE    allow-list entry matches nothing: {e['file']} [{e['kind']}] {e['text']}")
    print(f"scanned {len(tracked())} tracked files: {len(bad)} not allowed, {len(allowed)} allowed, {len(stale)} stale allow-list entries; {COLUMNS_READ[0]} SQLite database(s), {COLUMNS_READ[1]} columns read through SQLite")
    sys.exit(1 if bad or stale else 0)


main()
