"""Disposable HTTP fixtures and actual Avalonia/LibVLC attachment viewer checks."""
import argparse
import base64
import io
import json
import math
import os
from pathlib import Path
import secrets
import socket
import struct
import subprocess
import sys
import tempfile
import time
import urllib.request
import wave


def gif():
    def frame(color):
        codes = [4, color, 4, color, 4, color, 4, color, 5]
        bits = sum(code << (3 * i) for i, code in enumerate(codes))
        data = bits.to_bytes(4, 'little')
        return (b'!\xf9\x04\x00\x0a\x00\x00\x00,\x00\x00\x00\x00\x02\x00\x02\x00\x00'
                + b'\x02' + bytes([len(data)]) + data + b'\x00')
    return b'GIF89a\x02\x00\x02\x00\x80\x00\x00\xff\x00\x00\x00\x00\xff' + frame(0) + frame(1) + b';'


def video():
    def chunk(kind, payload):
        return kind + struct.pack('<I', len(payload)) + payload + (b'\x00' if len(payload) % 2 else b'')
    def listing(kind, payload):
        return chunk(b'LIST', kind + payload)
    width, height, count, fps = 160, 120, 40, 10
    size = width * height * 3
    avih = struct.pack('<14I', 100000, size * fps, 0, 0x10, count, 0, 1, size, width, height, 0, 0, 0, 0)
    strh = struct.pack('<4s4sIHHIIIIIIIIhhhh', b'vids', b'DIB ', 0, 0, 0, 0, 1, fps, 0, count, size, 0xffffffff, 0, 0, 0, width, height)
    strf = struct.pack('<IiiHHIIiiII', 40, width, height, 1, 24, 0, size, 0, 0, 0, 0)
    headers = listing(b'hdrl', chunk(b'avih', avih) + listing(b'strl', chunk(b'strh', strh) + chunk(b'strf', strf)))
    frames, index, offset = [], [], 4
    for n in range(count):
        pixels = bytes([20 + n * 4, 150, 240 - n * 4]) * (width * height)
        encoded = chunk(b'00db', pixels)
        frames.append(encoded)
        index.append(struct.pack('<4sIII', b'00db', 0x10, offset, size))
        offset += len(encoded)
    payload = b'AVI ' + headers + listing(b'movi', b''.join(frames)) + chunk(b'idx1', b''.join(index))
    return b'RIFF' + struct.pack('<I', len(payload)) + payload


def audio():
    output = io.BytesIO()
    with wave.open(output, 'wb') as file:
        file.setparams((1, 2, 16000, 0, 'NONE', 'not compressed'))
        file.writeframes(b'\x00\x00' * 64000)
    return output.getvalue()


def main():
    sys.stdout.reconfigure(encoding='utf-8')
    parser = argparse.ArgumentParser()
    parser.add_argument('--out', required=True, type=Path)
    args = parser.parse_args()
    repo = Path(__file__).resolve().parents[2]
    output = args.out.resolve()
    output.mkdir(parents=True, exist_ok=False)
    with tempfile.TemporaryDirectory(prefix='messenger-viewer-check-') as directory:
        temp = Path(directory)
        for project, name in [('backend', 'backend'), ('tests/AttachmentViewerChecks', 'checks')]:
            subprocess.run(['dotnet', 'build', project, '-c', 'Release', '-o', str(temp / name), '--nologo', '-v', 'quiet'], cwd=repo, check=True)
        with socket.socket() as sock:
            sock.bind(('127.0.0.1', 0))
            port = sock.getsockname()[1]
        address = f'http://127.0.0.1:{port}'
        base = address + '/messenger'
        env = {**os.environ, 'ASPNETCORE_URLS': address, 'Db': str(temp / 'check.db'),
               'MESSENGER_FILES': str(temp / 'files'), 'MESSENGER_DEV_SEED': 'false', 'MESSENGER_ANTISPAM': 'false',
               'MESSENGER_KEY': base64.b64encode(secrets.token_bytes(32)).decode(), 'Logging__LogLevel__Default': 'Warning'}
        with (temp / 'runtime.log').open('w+', encoding='utf-8') as log:
            server = subprocess.Popen(['dotnet', str(temp / 'backend/Messenger.Api.dll')], cwd=temp, env=env,
                                      stdout=log, stderr=log, creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0)
            def request(route, token=None, body=None):
                headers = {'Content-Type': 'application/json'}
                if token:
                    headers['Authorization'] = 'Bearer ' + token
                req = urllib.request.Request(base + route, data=json.dumps(body).encode() if body is not None else None, headers=headers)
                with urllib.request.urlopen(req, timeout=20) as response:
                    raw = response.read()
                    return json.loads(raw) if raw else None
            try:
                for _ in range(100):
                    try:
                        request('/health')
                        break
                    except OSError:
                        time.sleep(.1)
                else:
                    raise RuntimeError('Temporary server did not start')
                credentials = {'login': 'viewertest', 'password': 'temporary-test-password'}
                request('/auth/register', body=credentials)
                token = request('/auth/login', body=credentials)['user_session_token']
                peer = {'login': 'viewerpeer', 'password': 'temporary-test-password'}
                request('/auth/register', body=peer)
                peer_token = request('/auth/login', body=peer)['user_session_token']
                peer_id = request('/users/me', peer_token)['id']
                chat = request('/chats', token, {'chat_id': secrets.token_hex(24), 'another_user_id': peer_id})['chat_id']
                other = request('/chats/group', token, {'chat_id': secrets.token_hex(24), 'title': 'Other', 'member_ids': [peer_id]})['chat_id']
                fixtures = [('report.txt', b'Attachment viewer test\n', 'text/plain'),
                            ('movie.avi', video(), 'video/x-msvideo'), ('voice.wav', audio(), 'audio/wav'),
                            ('animation.gif', gif(), 'image/gif'), ('unknown.xyz', b'opaque data', 'application/octet-stream'),
                            ('broken.mp3', b'not an audio file', 'audio/mpeg')]
                files = []
                for name, content, mime in fixtures:
                    path = temp / name
                    path.write_bytes(content)
                    message_id = chat + '.' + secrets.token_hex(16)
                    message_id = request(f'/chats/{chat}/messages', token, {'message_id': message_id, 'text': name})['message_id']
                    boundary = 'viewer' + secrets.token_hex(10)
                    payload = (f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="{name}"\r\nContent-Type: {mime}\r\n\r\n'.encode()
                               + content + f'\r\n--{boundary}--\r\n'.encode())
                    req = urllib.request.Request(base + f'/messages/{message_id}/attachments', data=payload,
                        headers={'Authorization': 'Bearer ' + token, 'Content-Type': 'multipart/form-data; boundary=' + boundary})
                    with urllib.request.urlopen(req, timeout=20) as response:
                        attachment = json.load(response)[0]
                    files.append({**attachment, 'path': str(path)})
                fixture = temp / 'fixture.json'
                fixture.write_text(json.dumps({'server': base, 'token': token, 'chat': chat, 'other': other, 'files': files}), encoding='utf-8')
                subprocess.run(['dotnet', str(temp / 'checks/AttachmentViewerChecks.dll'), str(fixture), str(output)],
                               cwd=temp, env=env, stdout=log, stderr=log, check=True, timeout=180)
            finally:
                server.terminate()
                try:
                    server.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    server.kill()
                    server.wait()
                log.flush()
                log.seek(0)
                for line in log:
                    if line.startswith(('PASS ', 'FAIL ', 'Unhandled exception.')):
                        print(line.rstrip())
    print('PASS attachment viewer integration:', output)


if __name__ == '__main__':
    main()
