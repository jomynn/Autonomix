import sys, glob, hashlib, sqlite3
sys.path.insert(0, '/private/tmp/claude-501/s/169521256382/scratchpad/e2e')
from common import *
data = S + '/verify/up/data'; repo = data + '/repos/demo'
def dump(tables):
    c = sqlite3.connect(data + '/autonomix.db')
    try: return {t: c.execute(f'SELECT * FROM "{t}" ORDER BY 1,2').fetchall() for t in tables}
    finally: c.close()
def schema(): return sql(data, "SELECT type,name,sql FROM sqlite_master ORDER BY name")
results = []
def check(name, cond): results.append(cond); print(('PASS ' if cond else 'FAIL ') + name)

old = Server(OLD, data, 5311)
try:
    profile = old.ok('GET', '/status')['runProfiles'][0]
    project = old.ok('POST', '/projects', {'name': 'legacy', 'repoPath': repo, 'baseRef': 'main', 'verifyProfile': profile})['id']
    def node(t, n, parent=None): return old.ok('POST', f'/projects/{project}/nodes', {'nodeType': t, 'name': n, 'parentNodeId': parent})['id']
    m = node('Module', 'm'); f = node('SubFeature', 'f', m)
    a = node('Task', 'verified', f); b = node('Task', 'attested'); c = node('Task', 'waits'); d = node('Task', 'stuck')
    complete(old, data, repo, project, a, FIXED)
    complete(old, data, repo, project, b, FIXED + '\n# b\n', attested=True)
    old.ok('POST', '/dependencies', {'predecessorNodeId': b, 'successorNodeId': c})
    old.ok('POST', f'/nodes/{d}/blockers', {'category': 'MissingRequirement', 'severity': 'Low', 'description': 'x', 'resolutionCriteria': 'y'})
    before_view = {n['node']['name']: n for n in old.ok('GET', f'/projects/{project}/graph')['nodes']}
    check('old build: a task depending on attested work is Available (old rule)', before_view['waits']['status'] == 'Available')
finally: old.stop()

tables = [r[0] for r in sql(data, "SELECT name FROM sqlite_master WHERE type='table'")]
rows, shape = dump(tables), schema()

new = Server(NEW, data, 5311)
try:
    v = new.ok('GET', '/evidence/verify')
    check(f"new build: chain written by the old build verifies ({v['records']} records)", v['ok'])
    view = {n['node']['name']: n for n in new.ok('GET', f'/projects/{project}/graph')['nodes']}
    check('verified completion still reads VerifiedMerge', view['verified']['completion'] == 'VerifiedMerge' and view['verified']['unlockEligible'])
    check('attested completion still reads OwnerAttested', view['attested']['completion'] == 'OwnerAttested' and not view['attested']['unlockEligible'])
    check('the dependent of attested work is now Locked (intended change)', view['waits']['status'] == 'Locked')
    check('blocked and parent statuses are unchanged', all(view[n]['status'] == before_view[n]['status'] for n in ['verified', 'attested', 'stuck', 'm', 'f']))
    new.ok('GET', f'/projects/{project}/map'); new.ok('GET', f'/nodes/{a}'); new.ok('GET', f'/nodes/{m}/evidence?includeChildren=true')
    check('schema is unchanged by the new build', schema() == shape)
    check('no upgrade backup was needed', not glob.glob(data + '/autonomix.db.before-upgrade-*'))
    check('every stored row is unchanged after start and reads', dump(tables) == rows)

    node5 = new.ok('POST', f'/projects/{project}/nodes', {'nodeType': 'SubFeatureItem', 'name': 'sf', 'parentNodeId': f})['id']
    new.ok('POST', f'/projects/{project}/nodes', {'nodeType': 'Task', 'name': 'deep', 'parentNodeId': node5})
    check('the fifth level can be added to old data', new.ok('GET', '/evidence/verify')['ok'])
finally: new.stop()

# What an older build does once the new level exists (rollback safety).
old = Server(OLD, data, 5311)
try:
    status, _ = old.call('GET', f'/projects/{project}/graph')
    check(f'rollback: the old build cannot read a graph holding SubFeatureItem (HTTP {status})', status >= 500)
finally: old.stop()
print(f'{sum(results)}/{len(results)} passed')
