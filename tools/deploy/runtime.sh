#!/bin/sh
set -eu

fail() { printf '%s\n' "$*" >&2; exit 1; }

test "$(id -u)" -eq 0 || fail 'Use root SSH or enable passwordless sudo.'
case "$(uname -s):$(uname -m)" in
    Linux:x86_64|Linux:aarch64|Linux:arm64) ;;
    *) fail 'A Linux x64/arm64 server is required.' ;;
esac

need_docker=false
if ! command -v docker >/dev/null 2>&1; then
    need_docker=true
fi

set --
if ! command -v python3 >/dev/null 2>&1; then
    set -- python3
fi
if "$need_docker"; then
    set -- "$@" docker.io ca-certificates
fi

if test "$#" -gt 0; then
    test -r /etc/os-release || fail 'Cannot identify the Linux distribution.'
    . /etc/os-release
    case "${ID:-}" in
        debian|ubuntu) ;;
        *) fail 'Automatic dependency installation supports Debian and Ubuntu. This distribution needs Docker and Python 3.9+.' ;;
    esac
    export DEBIAN_FRONTEND=noninteractive
    apt-get -o Acquire::Retries=2 update >&2
    if "$need_docker" && apt-cache show docker-buildx >/dev/null 2>&1; then
        set -- "$@" docker-buildx
    fi
    apt-get -o DPkg::Lock::Timeout=60 --no-remove install -y --no-install-recommends "$@" >&2
fi

python3 -c 'import sys; sys.exit(sys.version_info < (3, 9))' ||
    fail 'Python 3.9 or newer is required.'

if ! docker info >/dev/null 2>&1; then
    if test -d /run/systemd/system && test "$(systemctl show docker.service -p LoadState --value)" = loaded; then
        if "$need_docker"; then
            systemctl enable --now docker.service >&2
        else
            systemctl start docker.service >&2
        fi
    elif command -v service >/dev/null 2>&1 && test -x /etc/init.d/docker; then
        service docker start >&2
    else
        fail 'Docker is installed but its daemon is unavailable.'
    fi
    attempts=0
    until docker info >/dev/null 2>&1; do
        attempts=$((attempts + 1))
        test "$attempts" -lt 15 || fail 'Docker is installed but its daemon did not become ready.'
        sleep 1
    done
fi
