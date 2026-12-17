import sys
sys.path.insert(0, '/private/tmp/claude-501/s/169521256382/scratchpad/e2e')
from common import *
data = S + '/verify/tail/data'
srv = Server(NEW, data, 5315)
try:
    before = srv.ok('GET', '/evidence/verify')
    print('before:', before['ok'], before['records'])
    sql(data, 'DELETE FROM Evidence WHERE Id > (SELECT MAX(Id) - 3 FROM Evidence)')
    after = srv.ok('GET', '/evidence/verify')
    print('after removing the newest 3 records:', after['ok'], after['records'])
finally: srv.stop()
