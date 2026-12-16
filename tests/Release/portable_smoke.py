"""Smoke-test an extracted portable distribution without installing an SDK."""
import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import time
from urllib import request
from urllib.error import URLError


def wait(check, timeout=45):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            value = check()
            if value:
                return value
        except (URLError, ConnectionError, TimeoutError):
            pass
        time.sleep(.25)
    raise RuntimeError("Timed out waiting for the local service")


def run(app, work):
    log = work / 'startup.log'
    env = dict(os.environ, HOME=str(work), XDG_DATA_HOME=str(work), DOTNET_ROOT=str(work / 'missing'),
               DOTNET_MULTILEVEL_LOOKUP='0', LETHEWAKE_CREDENTIAL_HOME=str(work))
    with log.open('w') as output:
        server = subprocess.Popen([app / 'lethewake.sh'], cwd=work, env=env,
                                  stdout=output, stderr=subprocess.STDOUT)
    try:
        url = wait(lambda: re.search(r'http://127.0.0.1:\d+', log.read_text())).group()

        def api(path, body=None):
            headers = {'X-LetheWake-Editor': '1', 'X-LetheWake-Format': '2', 'Content-Type': 'application/json'}
            data = None if body is None else json.dumps(body).encode()
            with request.urlopen(request.Request(url+'/api/'+path, data, headers), timeout=15) as r:
                return json.load(r)

        def overview():
            return api('overview')

        def command(op, **options):
            return api('workspace/'+op, dict(version=overview()['configVersion'], **options))

        def sync(action):
            task = api('tasks/run', dict(action=action, tableName='orders'))
            result = wait(lambda: next((x for x in api('tasks') if x['taskId'] == task['taskId']
                                       and x['status'] != 'Running'), None))
            assert result['status'] == 'Succeeded', result['errorMessage']
            return overview()['workspace']['orders']

        assert overview()['workspace']['welcome']
        command('demo')
        wait(lambda: overview()['workspace']['demo'])
        assert len(api('tables/orders/preview?limit=5')['rows']) == 5
        counts = [sync('sync-full')]
        command('append')
        counts += [sync('sync-inc'), sync('sync-inc')]
        assert counts == [5, 7, 7], counts
        print('Demo', counts, flush=True)
        command('start', name='orders', interval=6, inspect=30)
        wait(lambda: (overview()['daemon']['cycleCount'] or 0) > 0)
        command('stop')
        wait(lambda: overview()['daemon']['state'] == 'Stopped')
        command('new', name='Trial')
        wait(lambda: overview()['projectName'] == 'Trial')
        assert api('tables') == []
        assert 'Trial' in api('workspace')['items']
        print('Schedule, stop, project isolation PASS', flush=True)
    finally:
        server.terminate()
        server.wait(25)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('distribution', type=Path)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix='lw-desktop-') as sandbox:
        run(args.distribution.resolve(), Path(sandbox))
