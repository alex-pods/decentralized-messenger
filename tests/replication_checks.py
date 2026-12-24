"""Exercise the real API on loopback with independent temporary state directories."""
import argparse
import base64
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import subprocess
import tempfile
import time
import urllib.error
import urllib.request


def port():
    with socket.socket() as sock:
        sock.bind(('127.0.0.1', 0))
        return sock.getsockname()[1]


def call(base, path, auth=None, body=None, method=None, expected=None):
    headers = {}
    if auth:
        headers['Authorization'] = 'Bearer ' + auth
    if isinstance(body, bytes):
        headers['Content-Type'] = 'multipart/form-data; boundary=media'
        body = (b'--media\r\nContent-Disposition: form-data; name="file"; filename="sample.png"\r\n'
                b'Content-Type: image/png\r\n\r\n' + body + b'\r\n--media--\r\n')
    elif body is not None:
        headers['Content-Type'] = 'application/json'
        body = json.dumps(body).encode()
    try:
        with urllib.request.urlopen(urllib.request.Request(base + path, body, headers, method=method), timeout=5) as r:
            assert expected is None or r.status == expected, (path, r.status)
            data = r.read()
            if data and r.headers.get_content_type() == 'application/json':
                return json.loads(data)
            return data
    except urllib.error.HTTPError as exc:
        if exc.code != expected:
            raise AssertionError((path, exc.code, exc.read()[:300])) from exc


def wait_for(check, timeout=20):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            value = check()
            if value:
                return value
        except OSError:
            pass
        time.sleep(.1)
    raise AssertionError('Timed out waiting for ' + str(check))


def check(root, dll):
    token = secrets.token_hex(32)
    admin = secrets.token_hex(32)
    key = base64.b64encode(secrets.token_bytes(32)).decode()
    children = {}
    addresses = {}

    def stop(name):
        proc = children.pop(name)
        if proc.poll() is None:
            proc.terminate()
            proc.wait(timeout=10)

    def start(name, role, source='', promote=False, master=key, reject=False, managed=False):
        folder = root / name
        folder.mkdir(exist_ok=True)
        url = addresses.setdefault(name, f'http://127.0.0.1:{port()}')
        env = {k: v for k, v in os.environ.items() if not k.upper().startswith('MESSENGER_')}
        env.update(ASPNETCORE_URLS=url, Db=str(folder / 'server.db'), MESSENGER_KEY=master,
                   MESSENGER_FILES=str(folder / 'files'), MESSENGER_ANTISPAM='false',
                   MESSENGER_SEARCH='false', MESSENGER_DEV_SEED='false', MESSENGER_PATH_BASE='/test',
                   MESSENGER_REPLICATION_ROLE=role, MESSENGER_REPLICATION_SOURCE=source,
                   MESSENGER_REPLICATION_TOKEN=token, MESSENGER_REPLICATION_INTERVAL='1',
                   MESSENGER_REPLICATION_PROMOTE=str(promote).lower())
        if managed:
            env['MESSENGER_REPLICATION_ADMIN_TOKEN'] = admin
        with (folder / 'log.txt').open('ab') as log:
            proc = children[name] = subprocess.Popen(['dotnet', str(dll)], cwd=folder, env=env,
                stdout=log, stderr=log, creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
        if reject:
            assert proc.wait(timeout=10) != 0
            stop(name)
            return
        def ready():
            assert proc.poll() is None, 'Server exited: ' + name
            return call(url + '/test', '/health')
        wait_for(ready)
        return url + '/test'

    def status(base):
        return call(base, '/replication/status', token)['status']

    def panel(base):
        return call(base, '/replication/admin', admin)

    def change(base, role, source=None, promote=False):
        prior = panel(base)
        path = '/replication/admin' + ('/promote' if promote else '')
        call(base, path, admin, {'revision': prior['revision'], 'role': role, 'source': source,
                                'interval': 1, 'previousStopped': promote}, expected=202)
        def restarted():
            state = panel(base)
            return state['revision'] != prior['revision'] and state['role'] == role and state
        return wait_for(restarted)

    def synced(base, files, since=None):
        def complete():
            s = status(base)
            return s['state'] == 'ready' and s['files'] == files and s['lastSuccessUtc'] != since and s
        return wait_for(complete)

    try:
        original = start('a', 'standalone')
        call(original, '/replication/snapshot', token, expected=401)
        stop('a')
        a = start('a', 'primary')
        nonce = {'nonce': base64.b64encode(secrets.token_bytes(32)).decode()}
        identity = call(a, '/identity/proof', body=nonce)['public_key']
        for user in ('alice', 'bob'):
            credentials = {'login': user, 'password': 'password1'}
            call(a, '/auth/register', body=credentials)
            session = call(a, '/auth/login', body=credentials)['user_session_token']
            if user == 'alice':
                alice = session
                uid = call(a, '/users/me', alice)['id']
        bob = call(a, '/users/me', session)['id']
        chat = secrets.token_hex(24)
        call(a, '/chats', alice, {'another_user_id': bob, 'chat_id': chat})
        history = '/chats/' + chat + '/messages'
        mid = chat + '.' + secrets.token_hex(16)
        call(a, history, alice, {'message_id': mid, 'text': 'First message'})
        picture = b'\x89PNG\r\n\x1a\n' + secrets.token_bytes(512)
        call(a, '/users/me/avatar', alice, picture)
        attachment = call(a, '/messages/' + mid + '/attachments', alice, picture)[0]['id']
        for auth in (None, alice, 'x' * 64):
            call(a, '/replication/snapshot', auth, expected=401)
        call(a, '/replication/files/other/secret', token, expected=404)
        call(a, '/replication/admin', admin, expected=404)
        managed = start('managed', 'standalone', managed=True)
        change(managed, 'primary')
        assert status(managed)['state'] == 'primary'
        change(managed, 'standalone')
        stop('managed')
        for name in ('b', 'c', 'bad'):
            (root / name).mkdir()
            shutil.copyfile(root / 'a/server.db.identity.key', root / name / 'server.db.identity.key')
        wrong = start('bad', 'replica', a, master=base64.b64encode(secrets.token_bytes(32)).decode())
        wait_for(lambda: status(wrong)['state'] == 'retrying')
        assert status(wrong)['lastSuccessUtc'] is None
        stop('bad')
        start('bad', 'primary', promote=True, reject=True)
        b = start('b', 'setup', managed=True)
        assert call(b, '/identity/proof', body=nonce)['public_key'] == identity
        for auth in (None, alice, token):
            call(b, '/replication/admin', auth, expected=401)
        setup = panel(b)
        assert setup['role'] == 'setup' and token not in json.dumps(setup) and admin not in json.dumps(setup)
        call(b, '/replication/admin', admin, {'revision': setup['revision'], 'role': 'replica',
                                             'source': 'http://example.org', 'interval': 1}, expected=400)
        assert change(b, 'replica', a)['source'] == a
        call(b, '/replication/admin', admin, {'revision': setup['revision'], 'role': 'primary'}, expected=409)
        current = panel(b)
        call(b, '/replication/admin', admin, {'revision': current['revision'], 'role': 'primary'}, expected=409)
        call(b, '/replication/admin/promote', admin, {'revision': current['revision']}, expected=409)
        change(b, 'replica', a)
        stop('b')
        b = start('b', 'setup', managed=True)
        assert panel(b)['role'] == 'replica'
        print('PASS admin authentication, setup, client proof, configuration, safety guards and persistence', flush=True)
        c = start('c', 'replica', a)
        call(b, '/auth/register', body=credentials, expected=503)
        call(b, '/replication/snapshot', token, expected=404)
        synced(b, 2)
        synced(c, 2)
        wait_for(lambda: status(b)['downloaded'] == 0)
        print('PASS standalone, authentication, wrong keys, two replicas, media reuse', flush=True)
        stop('c')
        # A file unavailable during the pull must not replace the last complete generation.
        manifest = root / 'c/server.db.replica/current.json'
        before = manifest.read_bytes()
        call(a, '/messages/' + mid, alice, {'text': 'Edited'}, 'PATCH')
        second = chat + '.' + secrets.token_hex(16)
        call(a, history, session, {'message_id': second, 'text': 'Second'})
        existing = set((root / 'a/files/attachments').glob('*.bin'))
        call(a, '/messages/' + second + '/attachments', session, picture)
        new_file, = set((root / 'a/files/attachments').glob('*.bin')) - existing
        unavailable = new_file.with_suffix('.offline')
        new_file.rename(unavailable)
        c = start('c', 'replica', a)
        wait_for(lambda: status(c)['error'] == 'HTTP 404')
        assert manifest.read_bytes() == before
        unavailable.rename(new_file)
        synced(c, 3)
        stop('c')
        synced(b, 3)
        call(a, '/messages/' + second, session, {'for_everyone': True}, 'DELETE')
        synced(b, 2)
        assert len(list((root / 'b/files/attachments').glob('*.bin'))) == 1
        c = start('c', 'replica', a)
        synced(c, 2)
        stop('a')
        wait_for(lambda: status(b)['state'] == 'retrying')
        last = status(b)['lastSuccessUtc']
        assert last
        a = start('a', 'primary')
        synced(b, 2, last)
        stop('a')
        stop('b')
        b = start('b', 'setup', managed=True)
        wait_for(lambda: status(b)['state'] == 'retrying')
        standby_media, = (root / 'b/files/attachments').glob('*.bin')
        standby_media.write_bytes(b'corrupt')
        call(b, '/replication/admin/promote', admin, {'revision': panel(b)['revision'], 'previousStopped': True}, expected=409)
        assert not (root / 'b/server.db').exists()
        standby_media.write_bytes(picture)
        change(b, 'primary', promote=True)
        assert call(b, '/identity/proof', body=nonce)['public_key'] == identity
        assert call(b, '/users/me', alice)['id'] == uid
        rows = call(b, history, alice)
        assert rows[0]['id'] == mid and rows[0]['text'] == 'Edited'
        assert rows[1]['content_state'] == 'deleted'
        assert call(b, '/attachments/' + str(attachment), session) == picture
        assert call(b, '/users/' + uid + '/avatar', session) == picture
        call(b, history, alice, {'message_id': chat + '.' + secrets.token_hex(16), 'text': 'After failover'})
        assert call(b, history, session)[-1]['sequence'] == 3
        stop('c')
        c = start('c', 'replica', b)
        synced(c, 2)
        stop('b')
        stop('c')
        start('c', 'primary', reject=True)
        c = start('c', 'primary', promote=True)
        assert call(c, history, alice)[-1]['text'] == 'After failover'
        stop('c')
        b = start('b', 'primary')
        assert call(b, history, alice)[-1]['text'] == 'After failover'
        print('PASS edits, deletes, reconnection, promotion, sessions, identity, downloads, sequence and restart')
    except Exception:
        for log in root.glob('*/log.txt'):
            print(log.parent.name, log.read_text(encoding='utf-8', errors='replace')[-1500:])
        raise
    finally:
        for name in list(children):
            stop(name)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--dll', type=Path)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix='replication-checks-') as temp:
        root = Path(temp)
        if not args.dll:
            subprocess.run(['dotnet', 'build', 'backend/Messenger.Api.csproj', '-c', 'Release',
                            '-p:NuGetAudit=false', '-o', str(root / 'build')],
                           cwd=Path(__file__).resolve().parents[1], check=True)
        check(root, args.dll.resolve() if args.dll else root / 'build/Messenger.Api.dll')
