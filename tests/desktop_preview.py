"""Build and exercise the desktop against a disposable local backend.

Requires .NET 8+ and a graphical desktop (or Xvfb on Linux). Only synthetic
accounts/messages are created. Runtime logs stay in a temporary directory.
"""
import argparse
import base64
from contextlib import closing
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import sqlite3
import subprocess
import tempfile
import time
import urllib.request


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--out", type=Path, required=True, help="New directory for PNG screenshots")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--mvp-only", action="store_true", help="Only account/settings/pins/composer checks")
    mode.add_argument("--images-only", action="store_true", help="Only message image sheet checks")
    mode.add_argument("--states-only", action="store_true", help="Only empty, failure and popup UI checks")
    mode.add_argument("--manual", action="store_true", help="Open a seeded, isolated desktop until the window closes")
    mode.add_argument("--secret-only", action="store_true", help="Exercise secret chats with three independent Desktop vaults")
    parser.add_argument("--secret-native", type=Path, help="Prebuilt native Secret Chat library for this platform")
    args = parser.parse_args()
    if args.secret_only and (not args.secret_native or not args.secret_native.is_file()):
        parser.error("--secret-only requires --secret-native pointing to the built library")
    output = args.out.resolve()
    output.mkdir(parents=True, exist_ok=False)
    repo = Path(__file__).resolve().parents[1]
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    address = f"http://127.0.0.1:{port}"
    with tempfile.TemporaryDirectory(prefix="messenger-ui-check-") as directory:
        temp = Path(directory)
        for project in ("backend", "desktop"):
            native = ([f"-p:SecretChatNativeLibrary={args.secret_native.resolve()}"]
                      if args.secret_native and project == "desktop" else [])
            subprocess.run(["dotnet", "build", project, "-c", "Release", "--nologo", "-v", "quiet",
                            "-o", str(temp / project), *native], cwd=repo, check=True)
        desktop = temp / "desktop/MessengerDesktop.dll"
        for check in ("--check-preferences", "--check-pins"):
            subprocess.run(["dotnet", str(desktop), check], cwd=repo, check=True)
        env = {**os.environ, "ASPNETCORE_URLS": address, "Db": str(temp / "check.db"),
               "MESSENGER_FILES": str(temp / "files"), "MESSENGER_DEV_SEED": "false",
               "MESSENGER_KEY": base64.b64encode(secrets.token_bytes(32)).decode(),
               "Logging__LogLevel__Default": "Warning"}
        if args.secret_only:
            env.update(MESSENGER_SECRET_CHATS="true", MESSENGER_ANTISPAM="false")
        with (temp / "runtime.log").open("w+", encoding="utf-8") as log:
            server = subprocess.Popen(["dotnet", str(temp / "backend/Messenger.Api.dll")],
                                      cwd=temp, env=env, stdout=log, stderr=log,
                                      creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0)
            try:
                for _ in range(100):
                    if server.poll() is not None:
                        raise RuntimeError("Temporary backend exited before becoming ready")
                    try:
                        with urllib.request.urlopen(address + "/messenger/health", timeout=1):
                            break
                    except OSError:
                        time.sleep(.1)
                else:
                    raise RuntimeError("Temporary backend did not become ready")
                if args.secret_only:
                    workspace = temp / "secret-fixture"
                    workspace.mkdir()
                    subprocess.run(["dotnet", str(desktop), "--preview-secret-chats", address + "/messenger", str(workspace)],
                                   cwd=temp, stdout=log, stderr=log, check=True, timeout=120)
                    check_secret_storage(temp / "check.db", workspace)
                    for screenshot in workspace.glob("*.png"):
                        shutil.copy2(screenshot, output / screenshot.name)
                elif args.manual:
                    print("Opening isolated desktop for manual testing", flush=True)
                    subprocess.run(["dotnet", str(desktop), "--preview-manual", address + "/messenger", str(output)],
                                   cwd=temp, stdout=log, stderr=log, check=True)
                else:
                    preview_mode = ("--preview-images" if args.images_only else "--preview-states" if args.states_only
                                    else "--preview-mvp" if args.mvp_only else "--preview")
                    checks = [] if args.images_only or args.states_only else [["--check", address + "/messenger"]]
                    for flags in [*checks, [preview_mode, address + "/messenger", str(output)]]:
                        subprocess.run(["dotnet", str(desktop), *flags], cwd=temp, stdout=log, stderr=log, check=True, timeout=240)
            finally:
                server.terminate()
                try:
                    server.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    server.kill()
                    server.wait()
                log.flush()
                log.seek(0)
                # Never dump raw HTTP/WebSocket logs: they can contain test session tokens.
                for line in log:
                    if line.startswith(("PASS ", "CHECK FAIL ", "PREVIEW FAIL ")):
                        print(line.rstrip())
    print(f"PASS {'isolated desktop closed' if args.manual else 'desktop integration and screenshots'}: {output}")


def check_secret_storage(database, workspace):
    with closing(sqlite3.connect(database)) as db:
        assert db.execute("PRAGMA integrity_check").fetchone() == ("ok",)
        assert db.execute("PRAGMA foreign_key_check").fetchall() == []
        assert db.execute("SELECT COUNT(*) FROM secret_devices").fetchone() == (3,)
        assert db.execute("SELECT COUNT(*) FROM secret_rooms").fetchone() == (1,)
        assert db.execute("SELECT COUNT(*) FROM secret_envelopes").fetchone() == (3,)
        assert db.execute("SELECT COUNT(*) FROM secret_envelopes WHERE delivered_at IS NOT NULL").fetchone() == (3,)
        assert db.execute("SELECT COUNT(*) FROM messages").fetchone() == (0,)
        assert db.execute("SELECT COUNT(*) FROM chats").fetchone() == (0,)
    vaults = list(workspace.glob("installations/*/*/vault"))
    assert len(vaults) == 3
    test_messages = ("Встречаемся в субботу в полдень у входа в парк.",
                     "Договорились. Возьму термос и что-нибудь к чаю.")
    for path in [database, database.with_name(database.name + "-wal"), *vaults]:
        if path.exists():
            contents = path.read_bytes()
            for message in test_messages:
                escaped = json.dumps(message, ensure_ascii=True)[1:-1].encode("ascii")
                assert message.encode("utf-8") not in contents and escaped not in contents.lower(), path.name
    print("PASS storage: two messages plus bootstrap as ciphertext, no regular chat or plaintext in SQLite or any vault")


if __name__ == "__main__":
    main()
