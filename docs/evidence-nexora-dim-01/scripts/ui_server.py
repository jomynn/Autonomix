import sys, json, signal, shutil
sys.path.insert(0, '/private/tmp/claude-501/s/169521256382/scratchpad/e2e')
from common import *
data = S + '/ui/data'; repo = data + '/repos/demo'
shutil.rmtree(S + '/ui', ignore_errors=True); os.makedirs(data + '/repos')
subprocess.run(['/Volumes/External/Autonomix-verify/scripts/make-disposable-repo.sh', data + '/repos', 'demo'], check=True, capture_output=True)
srv = Server(NEW, data, 5312)
ids = {}
profile = srv.ok('GET', '/status')['runProfiles'][0]
p = srv.ok('POST', '/projects', {'name': 'Demo product', 'repoPath': repo, 'baseRef': 'main', 'verifyProfile': profile})['id']
def node(t, n, parent=None):
    ids[n] = srv.ok('POST', f'/projects/{p}/nodes', {'nodeType': t, 'name': n, 'parentNodeId': parent})['id']; return ids[n]
def dep(a, b): srv.ok('POST', '/dependencies', {'predecessorNodeId': ids[a], 'successorNodeId': ids[b]})
node('Module', 'Equipment'); node('Feature', 'Registration', ids['Equipment']); node('SubFeature', 'Barcode intake', ids['Registration'])
node('SubFeatureItem', 'Label printing', ids['Barcode intake'])
node('Task', 'Print layout', ids['Label printing']); node('Task', 'Printer driver', ids['Label printing'])
node('Task', 'Scan endpoint', ids['Barcode intake']); node('Task', 'Audit trail', ids['Registration'])
node('Module', 'Reports'); node('Task', 'Monthly report', ids['Reports']); node('Task', 'Export', ids['Reports'])
complete(srv, data, repo, p, ids['Print layout'], FIXED)
complete(srv, data, repo, p, ids['Scan endpoint'], FIXED + '\n# scan\n', attested=True)
dep('Print layout', 'Audit trail'); dep('Scan endpoint', 'Monthly report'); dep('Monthly report', 'Export')
wi = srv.ok('POST', '/work-items', {'projectId': p, 'title': 'Driver attempt', 'prompt': 'p', 'writeRoots': ['src'], 'nodeId': ids['Printer driver']})
sql(data, "UPDATE WorkItem SET Status='Failed' WHERE Id=?", (wi['id'],))
srv.ok('POST', f"/nodes/{ids['Registration']}/blockers", {'category': 'MissingRequirement', 'severity': 'High', 'description': 'Which label stock is used?', 'resolutionCriteria': 'The Owner names it'})
json.dump({'project': p, 'ids': ids, 'workItem': wi['id'], 'url': srv.base, 'data': data}, open(S + '/ui/info.json', 'w'))
print('ready', flush=True)
signal.signal(signal.SIGTERM, lambda *_: (srv.stop(), sys.exit(0)))
signal.pause()
