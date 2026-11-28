"""Optional Azure host-only Bootstrap password delivery; never imported by the Runtime."""
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import time
import urllib.error
import urllib.request
import uuid

ROOT = Path('/srv/agentstration-preview')
GUARD = '''#!/bin/sh
set -eu
iptables -w -N DOCKER-USER 2>/dev/null || true
first=$(iptables -w -S DOCKER-USER | sed -n '/^-A /{p;q;}')
if [ "$first" != "-A DOCKER-USER -d 169.254.169.254/32 -j DROP" ]; then
  iptables -w -I DOCKER-USER 1 -d 169.254.169.254/32 -j DROP
fi
first=$(iptables -w -S FORWARD | sed -n '/^-A /{p;q;}')
if [ "$first" != "-A FORWARD -j DOCKER-USER" ]; then
  iptables -w -I FORWARD 1 -j DOCKER-USER
fi
'''


def require(value):
    if not value:
        raise ValueError('Preview credential host validation failed; no private provider output is exported.')


def private_write(path, value):
    require(not path.is_symlink())
    with open(path, 'w', opener=lambda name, flags: os.open(name, flags, 0o600)) as stream:
        stream.write(value)
    path.chmod(0o600)


def install_guard():
    """Install before granting the VM any data-plane role, including on existing guests."""
    path = Path('/usr/local/sbin/agentstration-preview-imds-guard')
    private_write(path, GUARD)
    path.chmod(0o700)
    override = Path('/etc/systemd/system/docker.service.d/credential-guard.conf')
    override.parent.mkdir(parents=True, exist_ok=True)
    private_write(override, '[Service]\nExecStartPre=' + str(path) + '\n')
    subprocess.run(['systemctl', 'daemon-reload'], check=True, capture_output=True, timeout=30)
    subprocess.run([str(path)], check=True, capture_output=True, timeout=30)
    verify_guard()


def verify_guard():
    result = subprocess.run(['iptables', '-w', '-S', 'DOCKER-USER'], check=True,
                            capture_output=True, text=True, timeout=30)
    require(next((line for line in result.stdout.splitlines() if line.startswith('-A ')), '')
            == '-A DOCKER-USER -d 169.254.169.254/32 -j DROP')
    forward = subprocess.run(['iptables', '-w', '-S', 'FORWARD'], check=True,
                             capture_output=True, text=True, timeout=30)
    require(next((line for line in forward.stdout.splitlines() if line.startswith('-A ')), '')
            == '-A FORWARD -j DOCKER-USER')
    # A host-network or privileged container could bypass a forwarding rule.
    result = subprocess.run(['docker', 'ps', '--all', '--quiet'], check=True,
                            capture_output=True, text=True, timeout=30)
    identifiers = result.stdout.split()
    require(len(identifiers) <= 100)
    if identifiers:
        inspected = subprocess.run(['docker', 'inspect', *identifiers], check=True,
                                   capture_output=True, text=True, timeout=30)
        for item in json.loads(inspected.stdout):
            host = item['HostConfig']
            require(host.get('NetworkMode') != 'host' and not host.get('Privileged')
                    and host.get('PidMode') != 'host'
                    and not host.get('CapAdd'))


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def exchange(url, method='GET', data=None, headers=None):
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), NoRedirect())
    request = urllib.request.Request(url, data=json.dumps(data).encode() if data is not None else None,
                                     headers=headers or {}, method=method)
    with opener.open(request, timeout=20) as response:
        require(response.geturl() == url)
        return json.loads(response.read(65537))


def secret_name(environment_id, owner_id):
    require(isinstance(environment_id, str) and re.fullmatch(r'[a-z][a-z0-9-]{0,39}', environment_id))
    return 'pv-' + environment_id + '-' + uuid.UUID(owner_id).hex + '-admin-password'


def validate_context(value, environment_id):
    require(isinstance(value, dict) and set(value) == {'vaultName', 'secretName', 'ownerId', 'principalId', 'environmentId'})
    require(value['environmentId'] == environment_id and re.fullmatch(r'[a-z][a-z0-9-]{1,22}[a-z0-9]', value['vaultName'])
            and '--' not in value['vaultName'])
    require(str(uuid.UUID(value['ownerId'])) == value['ownerId'] and str(uuid.UUID(value['principalId'])) == value['principalId'])
    require(value['secretName'] == secret_name(environment_id, value['ownerId']))
    return value


def password(directory):
    try:
        value = json.loads((directory / 'server-configuration.json').read_text())['Agentstration']['Bootstrap']['Secrets']['AdminPassword']
    except (OSError, KeyError, TypeError, ValueError):
        raise ValueError('The host Bootstrap password is unavailable; private configuration is withheld.') from None
    require(isinstance(value, str) and 16 <= len(value) <= 1024)
    return value


def publish(context, environment_id, root=ROOT):
    validate_context(context, environment_id)
    verify_guard()
    directory = root / 'state' / environment_id
    value = password(directory)
    token_url = ('http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01'
                 '&resource=https%3A%2F%2Fvault.azure.net&object_id=' + context['principalId'])
    secret_url = 'https://' + context['vaultName'] + '.vault.azure.net/secrets/' + context['secretName'] + '?api-version=7.4'
    # RBAC propagation can lag the assignment. Every retry stays bounded and host-only.
    deadline = time.monotonic() + 600
    for attempt in range(121):
        try:
            token = exchange(token_url, headers={'Metadata': 'true'})['access_token']
            response = exchange(secret_url, 'PUT', {'value': value, 'attributes': {'enabled': True},
                'tags': {'preview-owner': context['ownerId'], 'preview-environment': environment_id}},
                {'Authorization': 'Bearer ' + token, 'Content-Type': 'application/json'})
            require(re.fullmatch(re.escape(secret_url.split('?')[0]) + r'/[0-9a-f]{32}', response.get('id', '')))
            # Neither the token nor Key Vault's echoed secret value leaves this process.
            receipt = {'context': context, 'passwordSha256': hashlib.sha256(value.encode()).hexdigest()}
            private_write(root / 'credential-publication.json', json.dumps(receipt))
            return True
        except urllib.error.HTTPError as error:
            retry = error.code in (403, 429) or error.code == 400 and error.geturl() == token_url
            remaining = deadline - time.monotonic()
            if not retry or remaining <= 0 or attempt == 120:
                raise RuntimeError('Bootstrap password publication failed; provider output is withheld.') from None
            time.sleep(min(5, remaining))
    return False


def published(context, environment_id, root=ROOT):
    validate_context(context, environment_id)
    verify_guard()
    receipt = root / 'credential-publication.json'
    if not receipt.is_file() or receipt.is_symlink():
        return False
    try:
        receipt_value = json.loads(receipt.read_text())
        value = password(root / 'state' / environment_id)
    except (OSError, TypeError, ValueError):
        return False
    return receipt_value == {'context': context, 'passwordSha256': hashlib.sha256(value.encode()).hexdigest()}
