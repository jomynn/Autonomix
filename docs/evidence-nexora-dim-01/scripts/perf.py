import sys, json, random, shutil, hashlib, statistics, uuid, signal
from datetime import datetime, timedelta
sys.path.insert(0, '/private/tmp/claude-501/s/169521256382/scratchpad/e2e')
from common import *
data = S + '/perf/data'
shutil.rmtree(S + '/perf', ignore_errors=True)
srv = Server(NEW, data, 5313)
random.seed(1)
p = srv.ok('POST', '/projects', {'name': 'perf', 'repoPath': None or (data + '/repo'), 'baseRef': 'main', 'verifyProfile': srv.ok('GET', '/status')['runProfiles'][0]})['id'] if False else None
os.makedirs(data + '/repos', exist_ok=True)
subprocess.run(['/Volumes/External/Autonomix-verify/scripts/make-disposable-repo.sh', data + '/repos', 'demo'], check=True, capture_output=True)
p = srv.ok('POST', '/projects', {'name': 'perf', 'repoPath': data + '/repos/demo', 'baseRef': 'main', 'verifyProfile': srv.ok('GET', '/status')['runProfiles'][0]})['id']

c = sqlite3.connect(data + '/autonomix.db', timeout=60)
def insert(table, row):
    cols = c.execute(f'PRAGMA table_info("{table}")').fetchall()
    for _, name, typ, notnull, default, _pk in cols:
        if name not in row and notnull: row[name] = 0 if typ == 'INTEGER' else ''
    c.execute(f'INSERT INTO "{table}" ({",".join(chr(34)+k+chr(34) for k in row)}) VALUES ({",".join("?"*len(row))})', list(row.values()))
now = '2026-12-01 00:00:00'
nid = lambda: uuid.UUID(int=random.getrandbits(128)).hex
levels = [('Module', 5), ('Feature', 20), ('SubFeature', 40), ('SubFeatureItem', 80), ('Task', 355)]
nodes, previous = [], []
for kind, count in levels:
    made = []
    for i in range(count):
        n = {'Id': nid(), 'ProjectId': p, 'ParentNodeId': previous[i % len(previous)] if previous else None, 'NodeType': kind, 'Name': f'{kind} {i}',
             'Description': 'd' * 200, 'Priority': 0, 'Deferred': 0, 'CreatedAt': now, 'UpdatedAt': now}
        insert('DevelopmentNode', n); made.append(n['Id'])
    previous = made; nodes += made
tasks = previous
links = set()
while len(links) < 600:
    a, b = sorted(random.sample(range(len(tasks)), 2)); links.add((a, b))
for a, b in links:
    insert('NodeDependency', {'Id': nid(), 'ProjectId': p, 'PredecessorNodeId': tasks[a], 'SuccessorNodeId': tasks[b], 'DependencyType': 'FinishToStart', 'CreatedAt': now})
for i in range(50):
    insert('Blocker', {'Id': nid(), 'ProjectId': p, 'NodeId': random.choice(nodes), 'Category': 'TechnicalConstraint', 'Severity': 'Low',
                       'Description': 'x' * 200, 'Status': 'Open' if i % 2 else 'Resolved', 'ResolutionCriteria': 'y', 'CreatedAt': now})
items, agent_tasks = [], []
for i in range(300):
    w = nid(); t = nid(); items.append(w); agent_tasks.append(t)
    done = i < 180
    insert('WorkItem', {'Id': w, 'ProjectId': p, 'NodeId': tasks[i], 'Title': f'work {i}', 'Prompt': 'p' * 1000, 'Status': 'ReadyForOwner' if i < 240 else 'Failed',
                        'OwnerDecision': 'accepted' if done else None, 'CompletedAt': now if done else None, 'CompletedCommit': 'abc1234' if done else None,
                        'CompletionMethod': ('VerifiedMerge' if i < 150 else 'OwnerAttested') if done else None, 'VerificationJson': 'v' * 20000,
                        'DeveloperTaskId': t, 'CreatedAt': now, 'UpdatedAt': now})
    insert('Tasks', {'Id': t, 'SessionId': '', 'AgentId': 'a', 'WorkspaceId': '', 'Kind': 'Developer', 'Prompt': 'p', 'WriteRootsJson': '[]',
                     'WorkItemId': w, 'Status': 'Succeeded', 'Iterations': 1, 'ToolCalls': 1, 'CreatedAt': now})
# evidence, continuing the existing hash chain
last_id, prev = c.execute('SELECT Id, Hash FROM Evidence ORDER BY Id DESC LIMIT 1').fetchone()
start = datetime(2026, 12, 1); epoch = datetime(1, 1, 1); rows = []
for k in range(100_000 - last_id):
    i = last_id + 1 + k
    at = start + timedelta(milliseconds=k)
    ticks = (at - epoch) // timedelta(microseconds=1) * 10
    text = at.strftime('%Y-%m-%d %H:%M:%S.%f').rstrip('0').rstrip('.')
    if k < len(nodes): kind, typ, task, body = 'Observed', 'graph.node_added', None, {'id': nodes[k], 'projectId': p}
    elif k % 50 == 0: n = random.randrange(300); kind, typ, task, body = 'Observed', 'work_item_ready_for_owner', agent_tasks[n], {'id': items[n], 'current': 'x' * 100}
    else: n = random.randrange(3000); kind, typ, task, body = 'Executed', 'tool_executed', agent_tasks[n] if n < 300 else f'other{n}', {'tool': 'read_file', 'output': 'o' * 300}
    d = json.dumps(body, separators=(',', ':'))
    h = hashlib.sha256('\n'.join([str(i), task or '', kind, typ, str(ticks), d, prev]).encode()).hexdigest()
    rows.append((i, task, kind, typ, d, prev, h, text)); prev = h
c.executemany('INSERT INTO Evidence (Id,TaskId,Kind,Type,DataJson,PrevHash,Hash,At) VALUES (?,?,?,?,?,?,?,?)', rows)
c.commit(); c.close()

v = srv.ok('GET', '/evidence/verify')
print(f"seeded: {len(nodes)} nodes, {len(links)} dependencies, 50 blockers, 300 work items, {v['records']} evidence records, chain ok={v['ok']}")
def measure(path, warm=5, n=100, runs=3):
    out, size = [], 0
    for _ in range(runs):
        times = []
        for i in range(warm + n):
            r = urllib.request.Request(srv.base + '/api' + path, headers={'Authorization': 'Bearer ' + srv.token})
            t = time.perf_counter()
            with urllib.request.urlopen(r, timeout=120) as x: body = x.read()
            if i >= warm: times.append((time.perf_counter() - t) * 1000)
            size = len(body)
        times.sort(); out.append((times[n // 2], times[int(n * .95) - 1]))
    print(f"{path[:60]:60} p50 {max(a for a, _ in out):7.0f} ms  p95 {max(b for _, b in out):7.0f} ms  {size/1024:7.0f} KB  (worst of {runs} runs of {n})")
measure(f'/projects/{p}/map')
measure(f'/nodes/{tasks[0]}')
measure(f'/nodes/{tasks[354]}/evidence', n=20)                        # almost no records: scans the whole log
measure(f'/nodes/{nodes[0]}/evidence?includeChildren=true', n=20)      # a module: a page fills at once
measure(f'/nodes/{tasks[0]}/impact', n=30)
measure('/evidence/verify', n=10, runs=1)
json.dump({'url': srv.base, 'data': data, 'project': p}, open(S + '/perf/info.json', 'w'))
print('ready', flush=True)
signal.signal(signal.SIGTERM, lambda *_: (srv.stop(), sys.exit(0)))
signal.pause()
