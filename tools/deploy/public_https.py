"""Run a dedicated HTTPS reverse proxy for a public Messenger deployment."""
import errno
import ipaddress
import re
import socket
import subprocess
import time

LABEL = 'io.messenger.public-host'
CADDY = 'caddy:2.11.4-alpine'


def public_ip(host):
    try:
        address = ipaddress.ip_address(host)
    except ValueError:
        return None
    if (address.is_global and not address.is_multicast and not address.is_reserved
            and not getattr(address, 'ipv4_mapped', None) and '%' not in host):
        return address
    return None


def valid_host(host):
    if not isinstance(host, str) or not 1 <= len(host) <= 253:
        return False
    if host.endswith(('.internal', '.local', '.localhost', '.test', '.invalid', '.example', '.onion', '.home.arpa')):
        return False
    return public_ip(host) is not None or bool(re.fullmatch(
        r'(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z](?:[a-z0-9-]{0,61}[a-z0-9])?', host))


def url_host(host):
    return f'[{host}]' if ':' in host else host


def port_available(port):
    for family, address in [(socket.AF_INET, ('0.0.0.0', port)), (socket.AF_INET6, ('::', port))]:
        try:
            with socket.socket(family) as sock:
                sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
                if family == socket.AF_INET6:
                    sock.setsockopt(socket.IPPROTO_IPV6, socket.IPV6_V6ONLY, 1)
                sock.bind(address)
                sock.listen(1)
        except OSError as error:
            if family == socket.AF_INET6 and error.errno in (errno.EAFNOSUPPORT, errno.EADDRNOTAVAIL):
                continue
            return False
    return True


def proxy_names(name):
    return 'messenger_https_' + name, 'messenger_https_' + name + '_certs'


def check(name, host, inspect):
    proxy, data = proxy_names(name)
    if inspect('container', proxy):
        raise ValueError('This instance already has an HTTPS proxy.')
    if (existing := inspect('volume', data)) and existing['Labels'].get(LABEL) != host:
        raise ValueError('The retained certificate volume belongs to a different address. Use another instance name.')
    check_ports()


def check_ports():
    busy = [str(port) for port in (80, 443) if not port_available(port)]
    if busy:
        raise ValueError('Automatic HTTPS requires free TCP ports 80 and 443. Busy: ' + ', '.join(busy))


def configuration(host, port, path):
    options, tls = '', ''
    if public_ip(host):
        options = f'    default_sni {host}\n'
        tls = """    tls {
        issuer acme {
            profile shortlived
        }
    }
"""
    return f"""{{
    admin off
    skip_install_trust
    servers {{
        protocols h1 h2
    }}
{options}}}
https://{url_host(host)} {{
{tls}    handle {path}/* {{
        reverse_proxy 127.0.0.1:{port}
    }}
    respond 404
}}
"""


def publish(request, docker, inspect, managed):
    name, host, port, path = (request[key] for key in ('name', 'public_host', 'port', 'path_base'))
    proxy, data = proxy_names(name)
    old_data = inspect('volume', data)
    mount = f'type=volume,source={data},target=/data'
    labels = ('--label', managed + '=true', '--label', LABEL + '=' + host)
    docker('volume', 'create', *labels, data, stdout=subprocess.DEVNULL)
    proxy_id = None
    try:
        docker('run', '--rm', '--network', 'none', '--mount', mount,
               '-i', '--entrypoint', 'sh', CADDY, '-c', 'cat > /data/Messenger.Caddyfile',
               input=configuration(host, port, path), stdout=subprocess.DEVNULL)
        proxy_id = docker('create', '--name', proxy, *labels, '--network', 'host',
                          '--restart', 'unless-stopped', '--read-only', '--cap-drop', 'ALL',
                          '--cap-add', 'NET_BIND_SERVICE', '--security-opt', 'no-new-privileges',
                          '--log-opt', 'max-size=10m', '--log-opt', 'max-file=2',
                          '--mount', mount, '--tmpfs', '/config', '--entrypoint', 'caddy',
                          CADDY, 'run', '--config', '/data/Messenger.Caddyfile', '--adapter', 'caddyfile',
                          capture_output=True).stdout.strip()
        docker('start', proxy_id, stdout=subprocess.DEVNULL)
        # ACME continues asynchronously. Wait for the HTTP listener to confirm Caddy loaded.
        for _ in range(30):
            try:
                with socket.create_connection(('127.0.0.1', 80), timeout=.5):
                    if inspect('container', proxy)['State']['Running']:
                        return f'https://{url_host(host)}{path}'
            except OSError:
                pass
            time.sleep(.2)
        docker('logs', '--tail', '10', proxy, stdout=subprocess.DEVNULL)
        raise ValueError('The automatic HTTPS proxy did not start.')
    except Exception:
        if proxy_id:
            docker('rm', '-f', proxy_id, stdout=subprocess.DEVNULL)
        if not old_data:
            docker('volume', 'rm', data, stdout=subprocess.DEVNULL)
        raise


def remove(name, purge, docker, inspect):
    proxy, data = proxy_names(name)
    current = inspect('container', proxy)
    certificates = inspect('volume', data) if purge else None
    if current:
        docker('rm', '-f', current['Id'], stdout=subprocess.DEVNULL)
    if certificates:
        docker('volume', 'rm', data, stdout=subprocess.DEVNULL)

