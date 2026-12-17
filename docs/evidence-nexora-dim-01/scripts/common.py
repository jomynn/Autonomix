import json, os, sqlite3, subprocess, time, urllib.request, urllib.error
S = '/private/tmp/claude-501/s/169521256382/scratchpad'
NEW = '/Volumes/External/Autonomix-verify/src/Autonomix.Api'
OLD = S + '/base/src/Autonomix.Api'

class Server:
    """An API process on a throwaway data folder. Stops only what it started."""
    def __init__(self, project, data, port):
        assert data.startswith(S), 'throwaway data only'
        env = dict(os.environ, Autonomix__DataDir=data, Autonomix__Audit__Required='false',
                   DOTNET_CLI_TELEMETRY_OPTOUT='1', ASPNETCORE_ENVIRONMENT='Production')
        os.makedirs(data, exist_ok=True)
        self.log = open(data + '/api.log', 'a')
        self.p = subprocess.Popen(['dotnet', 'bin/Debug/net10.0/Autonomix.Api.dll', '--urls', f'http://127.0.0.1:{port}'],
                                  cwd=project, env=env, stdout=self.log, stderr=subprocess.STDOUT)
        self.base = f'http://127.0.0.1:{port}'
        for _ in range(80):
            time.sleep(0.5)
            assert self.p.poll() is None, 'server stopped: ' + open(data + '/api.log').read()[-2000:]
            try:
                urllib.request.urlopen(self.base + '/api/health', timeout=2); break
            except Exception: pass
        # the throwaway instance's token; never printed
        self.token = open(data + '/owner-token').read().strip()
    def call(self, method, path, body=None):
        r = urllib.request.Request(self.base + '/api' + path, method=method,
            data=None if body is None else json.dumps(body).encode(),
            headers={'Authorization': 'Bearer ' + self.token, 'Content-Type': 'application/json'})
        try:
            with urllib.request.urlopen(r, timeout=60) as x:
                t = x.read(); return x.status, (json.loads(t) if t else None)
        except urllib.error.HTTPError as e:
            t = e.read().decode(); return e.code, t
    def ok(self, method, path, body=None):
        s, b = self.call(method, path, body)
        assert s < 300, (method, path, s, b); return b
    def stop(self):
        self.p.terminate(); self.p.wait(30); self.log.close()

def sql(data, statement, args=()):
    c = sqlite3.connect(data + '/autonomix.db', timeout=30)
    try:
        rows = c.execute(statement, args).fetchall(); c.commit(); return rows
    finally: c.close()

def git(cwd, *a):
    env = dict(os.environ, GIT_CONFIG_GLOBAL='/dev/null', GIT_CONFIG_NOSYSTEM='1')
    return subprocess.run(['git', '-c', 'user.name=t', '-c', 'user.email=t@localhost', *a], cwd=cwd, env=env,
                          check=True, capture_output=True, text=True).stdout.strip()

FIXED = "def add(a, b):\n    return a + b\n\n\ndef double(a):\n    return a * 2\n"

def complete(srv, data, repo, project, node, content, attested=False):
    """Takes a task through accept, commit, merge and confirm. The change is written by hand: no agent runs."""
    wi = srv.ok('POST', '/work-items', {'projectId': project, 'title': 'change for ' + node[:6], 'prompt': 'p', 'writeRoots': ['src'], 'nodeId': node})
    open(wi['worktreePath'] + '/src/calc.py', 'w').write(content)
    sql(data, "UPDATE WorkItem SET Status='ReadyForOwner' WHERE Id=?", (wi['id'],))
    srv.ok('POST', f"/work-items/{wi['id']}/owner-decision", {'accept': True})
    git(wi['worktreePath'], 'add', '-A'); git(wi['worktreePath'], 'commit', '-qm', 'accepted')
    if attested:
        git(repo, 'merge', '-q', '--squash', wi['branch']); git(repo, 'commit', '-qm', 'squashed')
        srv.ok('POST', f"/work-items/{wi['id']}/confirm-merged", {'commit': git(repo, 'rev-parse', 'HEAD')})
    else:
        git(repo, 'merge', '-q', '--no-ff', '-m', 'merge', wi['branch'])
        srv.ok('POST', f"/work-items/{wi['id']}/confirm-merged", {})
    return wi['id']
