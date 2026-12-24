"""Docker-only helper sent over SSH. No systemd units, host runtime or permanent agent."""
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import socket
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.request
from urllib.parse import urlsplit
import public_https

MANAGED = 'io.messenger.deploy'
SOURCE = 'io.messenger.source'
INSTANCE = 'io.messenger.instance'


def docker(*args, **kwargs):
    return subprocess.run(['docker', *args], check=True, text=True, **kwargs)


def inspect(kind, name):
    result = subprocess.run(['docker', kind, 'inspect', name], capture_output=True, text=True)
    if result.returncode:
        if 'no such' in result.stderr.lower(): return None
        raise ValueError(result.stderr.strip())
    value = json.loads(result.stdout)[0]
    labels = value.get('Config', {}).get('Labels') if kind in ('container', 'image') else value.get('Labels')
    if (labels or {}).get(MANAGED) != 'true': raise ValueError('Refusing to touch unmanaged ' + kind + ': ' + name)
    return value


def upload_path(value):
    if not re.fullmatch(r'/tmp/messenger-deploy-[a-z0-9_]+/bundle.tar.gz', value or ''):
        raise ValueError('Invalid upload path')
    path = Path(value)
    if path.is_symlink() or path.parent.is_symlink(): raise ValueError('Upload symlink refused')
    if path.parent.exists() and path.parent.stat().st_uid not in (0, int(os.environ.get('SUDO_UID', os.getuid()))):
        raise ValueError('Upload owner mismatch')
    return path


def discard(value):
    path = upload_path(value)
    if path.parent.exists(): shutil.rmtree(path.parent)


def unpack(archive, output):
    total, seen = 0, set()
    with tarfile.open(archive, 'r:gz') as bundle:
        for item in bundle:
            path = PurePosixPath(item.name)
            total += item.size
            if (not item.isfile() or path.is_absolute() or '..' in path.parts or '\\' in item.name
                    or not path.parts or path.as_posix() in seen or total > 512 * 1024 ** 2 or len(seen) > 20000):
                raise ValueError('Unsafe deployment archive')
            seen.add(path.as_posix())
            if shutil.disk_usage(output).free < item.size + 64 * 1024 ** 2: raise ValueError('Insufficient disk space')
            target = output.joinpath(*path.parts)
            target.parent.mkdir(parents=True, exist_ok=True)
            with bundle.extractfile(item) as source, target.open('xb') as destination:
                shutil.copyfileobj(source, destination)
            target.chmod(0o644)


def validate(request):
    if not re.fullmatch(r'[a-z][a-z0-9-]{0,47}', request.get('name', '')): raise ValueError('Invalid instance name')
    if request.get('action') not in ['preflight', 'prepare', 'discard', 'deploy', 'status', 'logs', 'start', 'stop', 'remove', 'migrate']:
        raise ValueError('Unknown action')
    if type(request.get('purge_data', False)) is not bool: raise ValueError('Invalid purge flag')
    for key in ['apply','source_stopped']:
        if type(request.get(key,False)) is not bool: raise ValueError('Invalid '+key+' flag')
    if request.get('profile', 'legacy') not in ['current', 'legacy', 'v2']: raise ValueError('Invalid backend profile')
    if type(request.get('antiflood',False)) is not bool: raise ValueError('Invalid antiflood flag')
    secret_chats = request.get('secret_chats', False)
    retention = request.get('secret_retention_days', 30)
    if type(secret_chats) is not bool or type(retention) is not int or not 1 <= retention <= 365:
        raise ValueError('Invalid Secret Chat options')
    if (secret_chats or retention != 30) and request.get('profile') != 'current':
        raise ValueError('Secret Chat options require the current profile')
    source = request.get('asset_source')
    embeddings = request.get('embeddings_url')
    if embeddings is not None:
        if (request.get('profile') != 'current' or not isinstance(embeddings, str) or len(embeddings) > 2048
                or '\\' in embeddings or any(c.isspace() or ord(c) < 32 for c in embeddings)):
            raise ValueError('Invalid embeddings URL for this backend profile')
        url = urlsplit(embeddings)
        if url.scheme not in ('http', 'https') or not url.hostname or '@' in url.netloc or url.port == 0 or '?' in embeddings or '#' in embeddings:
            raise ValueError('Embedding service must be a private HTTP(S) URL without credentials, query or fragment')
    if source is not None:
        if (request.get('profile') != 'current' or not isinstance(source, str) or len(source) > 2048
                or '\\' in source or any(c.isspace() or ord(c) < 32 for c in source)):
            raise ValueError('Invalid asset source for this backend profile')
        url = urlsplit(source)
        if url.scheme != 'https' or not url.hostname or '@' in url.netloc or url.port == 0 or '?' in source or '#' in source:
            raise ValueError('Asset source must be an HTTPS directory URL')
    if request['action'] in ['preflight', 'deploy']:
        host = request.get('public_host')
        port = request.get('port')
        if type(port) is not int or not (1024 <= port <= 65535 or (port == 0 and host)):
            raise ValueError('Invalid API port')
        if request.get('listen') not in ['127.0.0.1', '0.0.0.0']: raise ValueError('Invalid bind address')
        if not re.fullmatch(r'(?:/[A-Za-z0-9_-]+)*', request.get('path_base', '')): raise ValueError('Invalid path base')
        if host is not None and (not public_https.valid_host(host) or request.get('profile') != 'current'
                                 or request['listen'] != '127.0.0.1' or not request['path_base']):
            raise ValueError('Automatic HTTPS requires a public IP or domain, the current profile, loopback and an API path')
    if request['action'] == 'deploy':
        if not re.fullmatch('[0-9a-f]{40}', request.get('revision', '')): raise ValueError('Invalid revision')
        if not re.fullmatch('[0-9a-f]{64}', request.get('sha256', '')): raise ValueError('Invalid digest')


def identity(request):
    parts = [request['repo'], request['branch'], request['revision']]
    if request.get('profile', 'legacy') != 'legacy': parts.append(request['profile'])
    return hashlib.sha256(json.dumps(parts).encode()).hexdigest()


def preflight(request):
    info = json.loads(docker('info', '--format', '{{json .}}', capture_output=True).stdout)
    if info['OSType'] != 'linux' or info['Architecture'] not in ['x86_64', 'aarch64', 'arm64']:
        raise ValueError('A Linux x64/arm64 Docker server is required')
    if inspect('container', 'messenger-' + request['name']): raise ValueError('Container already exists; remove it before deploy')
    if shutil.disk_usage('/tmp').free < 256 * 1024 ** 2: raise ValueError('Need 256 MiB free plus Docker image storage')
    if request.get('public_host'):
        public_https.check(request['name'], request['public_host'], inspect)
    arch = 'x64' if info['Architecture'] == 'x86_64' else 'arm64'
    return {'runtime': ('linux-musl-' if request.get('profile') == 'v2' else 'linux-') + arch}


def wait_ready(request, timeout=40):
    url = f"http://127.0.0.1:{request['port']}{request['path_base']}/health"
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            with opener.open(url, timeout=2) as response: health = json.load(response)
            if ready(health, request): return
        except (OSError, ValueError): pass
        time.sleep(.5)
    raise ValueError('Backend readiness failed')


def ready(health, request):
    if health.get('status') != 'ok': return False
    if request.get('profile') in ('current', 'v2'):
        # This branch has no revision field. The uploaded artifact/digest and container labels
        # provide revision provenance; health only confirms the expected v2 service is ready.
        return health.get('service') == 'messenger-backend-v2'
    return health.get('revision') == request['revision']


def deploy(request):
    preflight(request)
    name = request['name']
    container, volume = 'messenger-' + name, 'messenger-' + name + '-data'
    image = 'messenger-deploy/' + name + ':' + request['revision']
    source = identity(request)
    previous = inspect('volume', volume)
    if previous and previous['Labels'].get(SOURCE) != source:
        raise ValueError('Volume belongs to a different source/revision; migrate explicitly or use a new name')
    inspect('image', image)  # Never replace an unmanaged tag.
    archive = upload_path(request['upload'])
    digest = hashlib.sha256()
    with archive.open('rb') as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b''): digest.update(chunk)
    if digest.hexdigest() != request['sha256']: raise ValueError('Bundle digest mismatch')
    container_id = None
    built = False
    try:
        with tempfile.TemporaryDirectory(prefix='messenger-image-') as directory:
            output = Path(directory)
            unpack(archive, output)
            if (output/'REVISION').read_text().strip() != request['revision']: raise ValueError('Bundle revision mismatch')
            extra = ['--build-arg', 'RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:8.0-alpine'] if request.get('profile') == 'v2' else []
            docker('build', '--build-arg', 'BUILD_STAGE=prebuilt', *extra, '--label', MANAGED+'=true',
                   '--label', INSTANCE+'='+name, '--label', SOURCE+'='+source, '-t', image, directory,
                   env={**os.environ, 'DOCKER_BUILDKIT':'1'}, stdout=sys.stderr)
        built = True
        if not previous:
            docker('volume', 'create', '--label', MANAGED+'=true', '--label', SOURCE+'='+source, volume, stdout=subprocess.DEVNULL)
        # Fixed initialization command; no selected branch code is executed as root.
        docker('run', '--rm', '--network', 'none', '--user', '0:0', '--mount', 'type=volume,src='+volume+',dst=/state',
               '--entrypoint', 'sh', image, '-c', 'chown 1654:1654 /state && chmod 700 /state', stdout=subprocess.DEVNULL)
        profile=request.get('profile','legacy')
        extra=['-e','APP_DLL='+('MessengerBackend.dll' if profile=='legacy' else 'Messenger.Api.dll'),
               '-e','MESSENGER_DEPLOY_PROFILE='+profile,
               '-e','MESSENGER_DEV_SEED=false',
               '-e','MESSENGER_ANTISPAM='+str(request.get('antiflood',False)).lower()]
        if profile=='v2': extra+=['-e','DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1']
        if profile == 'current':
            extra += ['-e', 'MESSENGER_SECRET_CHATS=' + str(request.get('secret_chats', False)).lower(),
                      '-e', 'MESSENGER_SECRET_RETENTION_DAYS=' + str(request.get('secret_retention_days', 30))]
            extra += ['-e', 'MESSENGER_SEARCH=' + str(bool(request.get('embeddings_url'))).lower()]
            if request.get('embeddings_url'):
                extra += ['-e', 'MESSENGER_EMBEDDINGS_URL=' + request['embeddings_url']]
        if request.get('asset_source'):
            extra += ['-e', 'MESSENGER_ASSET_SOURCE=' + request['asset_source']]
        if request.get('public_host'):
            extra += ['--label', public_https.LABEL + '=' + request['public_host']]
        if not request['port']:
            with socket.socket() as reservation:
                reservation.bind(('127.0.0.1', 0))
                request = {**request, 'port': reservation.getsockname()[1]}
        container_id = docker('create', '--name', container, '--label', MANAGED+'=true',
            '--label', SOURCE+'='+source, '--restart', 'unless-stopped', '--read-only',
            '--cap-drop', 'ALL', '--security-opt', 'no-new-privileges', '--pids-limit', '128',
            '--memory', '256m', '--cpus', '1', '--tmpfs', '/tmp:rw,nosuid,noexec,size=64m',
            '--log-opt', 'max-size=10m', '--log-opt', 'max-file=2',
            '-p', f"{request['listen']}:{request['port']}:8080",
            '--mount', 'type=volume,src='+volume+',dst=/state',
            '-e', 'Logging__LogLevel__Microsoft.AspNetCore.Hosting.Diagnostics=Warning',
            '-e', 'MESSENGER_PATH_BASE='+request['path_base'], *extra, image, capture_output=True).stdout.strip()
        docker('start', container_id, stdout=subprocess.DEVNULL)
        wait_ready(request)
        result = {'name':name, 'revision':request['revision'], 'profile':request.get('profile','legacy'), 'container':container, 'volume':volume,
                'url':f"http://{request['listen']}:{request['port']}{request['path_base']}"}
        if profile == 'current':
            url = f"http://127.0.0.1:{request['port']}{request['path_base']}/identity/proof"
            opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
            proof = urllib.request.Request(url, b'{"nonce":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="}',
                                           {'Content-Type': 'application/json'})
            try:
                with opener.open(proof, timeout=4) as response:
                    import base64
                    result['fingerprint'] = hashlib.sha256(base64.b64decode(json.load(response)['public_key'], validate=True)).hexdigest()
            except (OSError, ValueError, KeyError, TypeError):
                pass  # Older current-profile revisions may not expose server identity.
        if request.get('public_host'):
            if not result.get('fingerprint'):
                raise ValueError('The backend did not provide its server identity.')
            result['public_url'] = public_https.publish(request, docker, inspect, MANAGED)
        return result
    except Exception:
        if container_id: docker('rm', '-f', container_id, stdout=subprocess.DEVNULL)
        if built: subprocess.run(['docker','image','rm', image], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        raise


def dispatch(request):
    validate(request)
    action, name = request['action'], request['name']
    container, volume = 'messenger-'+name, 'messenger-'+name+'-data'
    if action == 'preflight': return preflight(request)
    if action == 'prepare':
        directory = Path(tempfile.mkdtemp(prefix='messenger-deploy-', dir='/tmp'))
        if 'SUDO_UID' in os.environ: os.chown(directory, int(os.environ['SUDO_UID']), int(os.environ['SUDO_GID']))
        return {'upload': str(directory/'bundle.tar.gz')}
    if action == 'discard': discard(request['upload']); return {'status':'discarded'}
    if action == 'deploy': return deploy(request)
    if action == 'migrate':
        from migration import import_state
        return import_state(request,docker,inspect,wait_ready)
    current = inspect('container', container)
    if action == 'status': return {'name':name,'state': current['State'] if current else 'absent', 'data_retained': bool(inspect('volume',volume))}
    if action == 'remove':
        data = inspect('volume',volume)  # Validate ownership before removing anything.
        if not current or (current.get('Config', {}).get('Labels') or {}).get(public_https.LABEL):
            public_https.remove(name, request.get('purge_data', False), docker, inspect)
        images = docker('image','ls','--filter','label='+MANAGED+'=true','--filter','label='+INSTANCE+'='+name,
                        '--format','{{.Repository}}:{{.Tag}}', capture_output=True).stdout.splitlines()
        if current: docker('rm','-f',current['Id'],stdout=subprocess.DEVNULL)
        for image in images:
            if image != '<none>:<none>': docker('image','rm',image,stdout=subprocess.DEVNULL)
        if request.get('purge_data') and data: docker('volume','rm',volume,stdout=subprocess.DEVNULL)
        return {'name':name,'status':'removed','data_retained': bool(data) and not request.get('purge_data',False)}
    if not current: raise ValueError('Container not found')
    if action == 'logs':
        result = docker('logs','--tail','80',container,capture_output=True)
        return {'name':name,'logs':result.stdout+result.stderr}
    if (current.get('Config', {}).get('Labels') or {}).get(public_https.LABEL):
        proxy = inspect('container', public_https.proxy_names(name)[0])
        if action == 'stop' and proxy:
            docker('stop', proxy['Id'], stdout=subprocess.DEVNULL)
        if action == 'start':
            if not proxy:
                raise ValueError('The HTTPS proxy for this instance is missing.')
            if not proxy['State']['Running']:
                public_https.check_ports()
        docker(action, container, stdout=subprocess.DEVNULL)
        if action == 'start' and not proxy['State']['Running']:
            try:
                docker('start', proxy['Id'], stdout=subprocess.DEVNULL)
            except Exception:
                if not current['State']['Running']:
                    docker('stop', container, stdout=subprocess.DEVNULL)
                raise
    else:
        docker(action, container, stdout=subprocess.DEVNULL)
    return {'name':name,'status':action,'data_retained':True}


def main():
    import fcntl
    # Root or passwordless sudo; also serializes port/container/volume allocation.
    if os.geteuid() != 0: raise ValueError('Use root SSH or --sudo')
    with Path('/run/messenger-docker-deploy.lock').open('a') as lock:
        fcntl.flock(lock,fcntl.LOCK_EX)
        print(json.dumps(dispatch(json.load(sys.stdin))))


if __name__ == '__main__':
    try: main()
    except Exception as error:
        print(str(error),file=sys.stderr)
        sys.exit(1)
