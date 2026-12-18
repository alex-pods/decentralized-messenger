"""Isolated API, SQLite and Avalonia search checks; optionally exercise a real local ONNX service."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import urllib.request


def main():
    sys.stdout.reconfigure(encoding='utf-8')
    parser = argparse.ArgumentParser()
    parser.add_argument('--out', type=Path, required=True)
    parser.add_argument('--model-python', type=Path)
    parser.add_argument('--model-cache', type=Path)
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    output = args.out.resolve()
    output.mkdir(parents=True, exist_ok=False)
    with tempfile.TemporaryDirectory(prefix='messenger-search-suite-') as directory:
        temporary = Path(directory)
        build = temporary / 'build'
        subprocess.run(['dotnet', 'build', 'tests/SearchChecks', '-c', 'Release', '-o', str(build),
                        '-p:NuGetAudit=false', '--nologo', '-v', 'quiet'], cwd=root, check=True)

        def checks(extra=()):
            with (temporary / 'checks.log').open('w+', encoding='utf-8') as log:
                result = subprocess.run(['dotnet', str(build / 'SearchChecks.dll'), str(build / 'Messenger.Api.dll'),
                                         str(output), *extra], cwd=temporary, stdout=log, stderr=log, timeout=240)
                log.flush()
                log.seek(0)
                for line in log:
                    if line.startswith(('PASS ', 'FAIL ')):
                        print(line.rstrip(), flush=True)
                if result.returncode:
                    raise RuntimeError('Search checks failed; isolated temporary processes have been stopped')
        checks()
        if args.model_python:
            import socket
            with socket.socket() as sock:
                sock.bind(('127.0.0.1', 0))
                port = sock.getsockname()[1]
            environment = {**os.environ, 'EMBEDDING_PORT': str(port), 'EMBEDDING_HOST': '127.0.0.1',
                           'HF_HOME': str(args.model_cache.resolve() if args.model_cache else temporary / 'models'),
                           'HF_HUB_DISABLE_SYMLINKS_WARNING': '1'}
            with (temporary / 'model.log').open('w+', encoding='utf-8') as log:
                model = subprocess.Popen([str(args.model_python.resolve()), str(root / 'embeddings/server.py')],
                    cwd=root, env=environment, stdout=log, stderr=log,
                    creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0)
                try:
                    for _ in range(180):
                        try:
                            with urllib.request.urlopen(f'http://127.0.0.1:{port}/health', timeout=2) as response:
                                json.load(response)
                            break
                        except OSError:
                            if model.poll() is not None:
                                raise RuntimeError('Real embedding service did not start')
                            time.sleep(1)
                    else:
                        raise RuntimeError('Model startup timed out')
                    checks((f'http://127.0.0.1:{port}',))
                finally:
                    model.terminate()
                    model.wait(timeout=20)
    print('PASS search suite:', output)


if __name__ == '__main__':
    main()
