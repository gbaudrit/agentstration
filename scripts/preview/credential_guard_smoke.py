#!/usr/bin/env python3
"""Exercise the actual IMDS forwarding guard in an isolated disposable Docker network namespace."""
import json
import subprocess
import uuid

from credential_host import GUARD

IMAGE = 'docker.io/library/alpine@sha256:49340b346798875b5592e5d420241f2f9cfba5f47e62ebb1446a1b34734e898f'
PACKET_TEST = r'''
import json, os, socket, struct, subprocess, time
def run(*args):
    return subprocess.check_output(args, text=True)
run('ip', 'link', 'add', 'pv-host', 'type', 'veth', 'peer', 'name', 'pv-client')
run('ip', 'address', 'add', '10.91.0.1/24', 'dev', 'pv-host')
for interface in ('pv-host', 'pv-client'):
    run('ip', 'link', 'set', interface, 'up')
# No request can reach a real metadata service, even if the tested guard fails.
run('ip', 'link', 'add', 'imds-sink', 'type', 'dummy')
run('ip', 'link', 'set', 'imds-sink', 'up')
run('ip', 'route', 'add', '169.254.169.254/32', 'dev', 'imds-sink')
mac = lambda interface: bytes.fromhex(open('/sys/class/net/' + interface + '/address').read().strip().replace(':', ''))
source, target = socket.inet_aton('10.91.0.2'), socket.inet_aton('169.254.169.254')
header = struct.pack('!BBHHHBBH4s4s', 0x45, 0, 28, 1, 0, 64, 17, 0, source, target)
words = sum(struct.unpack('!10H', header))
while words >> 16:
    words = (words & 65535) + (words >> 16)
checksum = ~words & 65535
header = header[:10] + struct.pack('!H', checksum) + header[12:]
packet = mac('pv-host') + mac('pv-client') + b'\x08\x00' + header + struct.pack('!HHHH', 30000, 80, 8, 0)
for phase in ('initial', 'repaired'):
    if phase == 'repaired':
        run('iptables', '-F', 'DOCKER-USER')
        run('iptables', '-F', 'OUTPUT')
        run('iptables', '-I', 'FORWARD', '1', '-j', 'ACCEPT')
        run('/tmp/imds-guard')
    run('iptables', '-Z', 'DOCKER-USER')
    with socket.socket(socket.AF_PACKET, socket.SOCK_RAW) as sender:
        sender.bind(('pv-client', 0))
        sender.send(packet)
    time.sleep(0.1)
    rows = run('iptables', '-n', '-v', '-x', '-L', 'DOCKER-USER').splitlines()
    dropped = [int(row.split()[0]) for row in rows if 'DROP' in row and '169.254.169.254' in row]
    if not dropped or dropped[0] < 1:
        raise SystemExit('The real forwarded metadata packet was not dropped.')
    run('iptables', '-Z', 'OUTPUT')
    child = os.fork()
    if child == 0:
        os.setgid(10001)
        os.setuid(10001)
        try:
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as client:
                client.sendto(b'public-infrastructure-probe', ('169.254.169.254', 80))
        except OSError:
            pass
        os._exit(0)
    os.waitpid(child, 0)
    time.sleep(0.1)
    rows = run('iptables', '-n', '-v', '-x', '-L', 'OUTPUT').splitlines()
    blocked_infra = [int(row.split()[0]) for row in rows if 'DROP' in row and '169.254.169.254' in row]
    if not blocked_infra or blocked_infra[0] < 1:
        raise SystemExit('The host-network infrastructure UID could reach metadata.')
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as publisher:
        publisher.sendto(b'public-host-probe', ('169.254.169.254', 80))
    rows = run('iptables', '-n', '-v', '-x', '-L', 'OUTPUT').splitlines()
    after_root = [int(row.split()[0]) for row in rows if 'DROP' in row and '169.254.169.254' in row]
    if after_root != blocked_infra:
        raise SystemExit('The guard also blocked the host publisher.')
    print('GUARD_SMOKE=' + json.dumps({'phase': phase, 'metadataPacketsDropped': dropped[0],
          'hostInfrastructurePacketsDropped': blocked_infra[0], 'hostPublisherNotBlocked': True}))
'''


def main():
    identity = uuid.uuid4().hex
    name = 'agentstration-credential-guard-' + identity
    script = "set -eu\napk add --no-cache iptables iproute2 python3 >/dev/null\ncat > /tmp/imds-guard <<'GUARD'\n" + GUARD
    script += "GUARD\nchmod 700 /tmp/imds-guard\n/tmp/imds-guard\npython3 - <<'PACKET'\n" + PACKET_TEST + '\nPACKET\n'
    try:
        value = subprocess.run(['docker', 'run', '--rm', '--interactive', '--name', name,
                                '--label', 'io.agentstration.preview.guard-test=' + identity,
                                '--cap-add', 'NET_ADMIN', '--sysctl', 'net.ipv4.ip_forward=1', IMAGE, 'sh', '-s'],
                               input=script, text=True, capture_output=True, timeout=240)
        if value.returncode:
            raise RuntimeError('Isolated credential guard smoke failed: ' + value.stderr[-1500:])
        evidence = [json.loads(line.removeprefix('GUARD_SMOKE=')) for line in value.stdout.splitlines() if line.startswith('GUARD_SMOKE=')]
        if [item['phase'] for item in evidence] != ['initial', 'repaired']:
            raise RuntimeError('Missing real forwarding-guard evidence.')
        print(json.dumps({'isolatedNetworkNamespace': True, 'results': evidence}))
    finally:
        inspect = subprocess.run(['docker', 'inspect', name], text=True, capture_output=True, timeout=30)
        if inspect.returncode == 0:
            items = json.loads(inspect.stdout)
            if len(items) != 1 or items[0]['Config']['Labels'].get('io.agentstration.preview.guard-test') != identity:
                raise RuntimeError('Refusing to clean up an unowned guard test container.')
            subprocess.run(['docker', 'rm', '--force', items[0]['Id']], check=True, capture_output=True, timeout=30)


if __name__ == '__main__':
    main()
