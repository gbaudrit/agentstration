"""Azure VM adapter. ARM/OIDC and temporary OCI transport stay outside Agentstration."""
import base64
from contextlib import contextmanager, nullcontext
from datetime import datetime, timedelta, timezone
import hashlib
from http import HTTPStatus
import io
import json
import os
from pathlib import Path
import re
import subprocess
import tarfile
import tempfile
import time
import uuid

import contract
import deployment_profiles as profiles
import extensions
import lifecycle
import preview
import access
import capacity
import azure_credentials as credentials
import preview_mail

OWNER = 'agentstration.preview.owner'
ENVIRONMENT = 'agentstration.preview.environment'
REPOSITORY = 'agentstration.preview.repository'
API = '2024-07-01'
# Public infrastructure image, resolved once and pinned in the checked-in transport manifest.
TRANSPORT = preview.ROOT / 'deploy/preview/azure/transport.json'
DELETION_REASONS = {'manual', 'ttl', 'pr-closed', 'label-removed', 'redeploy'}


def timestamp(value):
    try:
        parsed = datetime.fromisoformat(value) if isinstance(value, str) and len(value) <= 40 else None
        preview.require(parsed is not None and parsed.tzinfo is not None, 'Invalid preview timestamp.')
        return parsed
    except (TypeError, ValueError):
        raise ValueError('Invalid preview timestamp.') from None


def validate_automation(request, value):
    contract.fields(value, ('pullRequest', 'optInEvent', 'optInAt', 'sourceSha', *(['redeployEvent'] if 'redeployEvent' in value else []),
                            *(['profileGuids'] if 'profileGuids' in value else [])))
    if 'profileGuids' in value:
        profiles.identities(value['profileGuids'])
    if 'deploymentProfiles' in request:
        preview.require(value.get('profileGuids', []) == [item['guid'] for item in request['deploymentProfiles']],
                        'Automatic association differs from the frozen deployment profile order.')
    preview.require(type(value['pullRequest']) is int and 1 <= value['pullRequest'] <= 9999999999
                    and request['environmentId'] == 'pr-' + str(value['pullRequest'])
                    and type(value['optInEvent']) is int and 1 <= value['optInEvent'] <= 99999999999999999999
                    and timestamp(value['optInAt']) is not None
                    and isinstance(value['sourceSha'], str) and preview.SHA.fullmatch(value['sourceSha']),
                    'Invalid automatic preview association.')
    if 'redeployEvent' in value:
        preview.require(type(value['redeployEvent']) is int and 1 <= value['redeployEvent'] <= 99999999999999999999,
                        'Invalid automatic reset association.')


def reset_owned(client, request, record, routes, reason, now=None):
    preview.require(reason in DELETION_REASONS, 'Invalid deletion reason.')
    # Persist intent before the first deletion, and completion only after both inventories converge.
    if not record.get('deletion') or record['deletion']['completedAt'] is not None:
        record['deletion'] = {'requestedAt': (now or datetime.now(timezone.utc)).isoformat(),
                              'completedAt': None, 'reason': reason}
        client.write(record)
    if routes:
        routes.withdraw()
    client.reset(record)
    preview.require(not client.resources(record), 'Reset is incomplete; owned Azure resources remain.')
    if routes:
        routes.destroy()
        preview.require(routes.tunnel() is None and routes.dns_record() is None,
                        'Reset is incomplete; owned Cloudflare resources remain.')
    record.update(destroyed=True, initialized=False)
    record['deletion']['completedAt'] = (now or datetime.now(timezone.utc)).isoformat()
    client.write(record)


def recorded_request(environment_id, subscription, resource_group, repository, client_factory=None):
    """Read only public selection metadata; the executor rechecks ownership under its lease."""
    preview.require(isinstance(environment_id, str) and preview.ENVIRONMENT_ID.fullmatch(environment_id), 'Invalid preview environment ID.')
    # A scope-only lookup must not resolve current image tags or apply new VM defaults.
    uuid.UUID(subscription)
    preview.require(isinstance(resource_group, str) and re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9_-]{0,79}', resource_group), 'Invalid dedicated Azure resource group.')
    lookup = {'environmentId': environment_id, 'target': {'subscriptionId': subscription, 'resourceGroup': resource_group}}
    with tempfile.TemporaryDirectory(prefix='agentstration-azure-lookup-') as temporary:
        client = (client_factory or Azure)(lookup, temporary)
        record = client.read()
        if record is None:
            client.resources(None)  # Refuse a false absence claim for an unmanaged namespace.
            return None
        request = contract.loads(json.dumps(record['request']))
        preview.require(request['provider'] == 'azure-vm' and request['environmentId'] == environment_id
                        and request['target']['subscriptionId'] == subscription and request['target']['resourceGroup'] == resource_group
                        and all(receipt['repository'].lower() == repository.lower() for receipt in request['deliveries'].values()),
                        'Recorded preview does not belong to this repository and configured Azure scope.')
        validate_record(request, record, 'status')
        return request


def error_codes(stderr):
    """Retain bounded Azure codes, never nested messages, targets or parameter values."""
    codes = []

    def collect(value, depth=0):
        if not isinstance(value, dict) or depth > 4 or len(codes) >= 6:
            return
        code = value.get('code')
        if isinstance(code, str) and re.fullmatch(r'[A-Za-z][A-Za-z0-9_.]{0,79}', code) and code not in codes:
            codes.append(code)
        for child in ('error', 'innererror'):
            collect(value.get(child), depth + 1)
        details = value.get('details', [])
        if isinstance(details, list):
            for detail in details[:10]:
                collect(detail, depth + 1)

    match = re.search(r'ERROR:\s*\(([A-Za-z][A-Za-z0-9_.]{0,79})\)', stderr)
    if match:
        codes.append(match[1])
    diagnostic = stderr.partition('ERROR:')[2].lstrip()
    # `az rest` wraps its JSON body in HTTPError's reason(body), unlike
    # resource commands. Recognize only standard HTTP failure phrases; never
    # search arbitrary provider messages for JSON or treat HTTP 404 alone as absence.
    wrapper = re.match(r'^([A-Za-z][A-Za-z -]{0,79})\(', diagnostic)
    wrapped = bool(wrapper and wrapper[1] in {status.phrase for status in HTTPStatus if status.value >= 400}
                   and diagnostic.rstrip().endswith(')'))
    if wrapped:
        diagnostic = diagnostic[wrapper.end():].rstrip()[:-1].strip()
    try:
        value, end = json.JSONDecoder().raw_decode(diagnostic)
        if wrapped and diagnostic[end:].strip():
            return codes
        collect(value)
    except ValueError:
        pass
    return codes


def command(arguments, *, timeout=180):
    completed = subprocess.run(arguments, text=True, capture_output=True, timeout=timeout)
    if completed.returncode:
        context = []
        for argument in arguments[:4]:
            if argument.startswith('-'):
                break
            context.append(argument)
        codes = error_codes(completed.stderr)
        reason = ' [' + ', '.join(codes) + ']' if codes else ''
        raise RuntimeError('Azure preview command failed (' + ' '.join(context) + ')' + reason
                           + '; provider output is withheld to protect credentials.')
    return completed.stdout.strip()


def prefix(request):
    target = request['target']
    identity = '/'.join((target['subscriptionId'].lower(), target['resourceGroup'].lower(), request['environmentId']))
    return 'pv-' + hashlib.sha256(identity.encode()).hexdigest()[:20]


def resource_ids(request):
    target = request['target']
    root = '/subscriptions/' + target['subscriptionId'] + '/resourceGroups/' + target['resourceGroup'] + '/providers/'
    name = prefix(request)
    return {kind: root + provider + '/' + name + suffix for kind, provider, suffix in (
        ('virtualMachine', 'Microsoft.Compute/virtualMachines', '-vm'), ('dataDisk', 'Microsoft.Compute/disks', '-data'),
        ('osDisk', 'Microsoft.Compute/disks', '-os'),
        ('networkInterface', 'Microsoft.Network/networkInterfaces', '-nic'), ('publicIp', 'Microsoft.Network/publicIPAddresses', '-pip'),
        ('virtualNetwork', 'Microsoft.Network/virtualNetworks', '-vnet'), ('networkSecurityGroup', 'Microsoft.Network/networkSecurityGroups', '-nsg'))}


def verify_identity(instance, record=None):
    identity = instance.get('identity') or {}
    principal = (record or {}).get('credential', {}).get('principalId')
    preview.require(identity.get('type') == 'SystemAssigned' and identity.get('principalId') == principal if principal
                    else identity.get('type') in (None, 'None'),
                    'Preview VM identity differs from its host-only credential ownership.')


def verify_vm(request, instance, record=None):
    target = request['target']
    verify_identity(instance, record)
    preview.require(instance['location'] == target['region'] and instance['hardwareProfile']['vmSize'] == target['vmSize']
                    and instance['storageProfile']['imageReference']['version'] == target['imageVersion'],
                    'Observed Azure VM location, size or OS version differs from the request.')


def tags(request, metadata):
    pr = re.match(r'pr-([0-9]+)(?:-|$)', request['environmentId'])
    return {OWNER: metadata['ownerId'], ENVIRONMENT: request['environmentId'],
            REPOSITORY: request['deliveries']['server']['repository'].lower(),
            'agentstration.preview.sha': request['sourceSha'], 'agentstration.preview.pr': pr[1] if pr else 'none',
            'agentstration.preview.created': metadata['createdAt'], 'agentstration.preview.expires': metadata['expiresAt']}


def inspect_owned(request, metadata, resources):
    """Only deterministic resource IDs in the dedicated RG are candidates for mutation."""
    ids = {value.lower() for value in resource_ids(request).values()}
    vm = resource_ids(request)['virtualMachine'].lower()
    relevant = []
    expected = tags(request, metadata) if metadata else {}
    parent_owned = any(item['id'].lower() == vm and metadata
                       and all((item.get('tags') or {}).get(key) == expected[key] for key in (OWNER, ENVIRONMENT, REPOSITORY))
                       for item in resources)
    for item in resources:
        identifier = item['id'].lower()
        if item['name'].lower().startswith(prefix(request)):
            # Azure creates the OS disk on behalf of the VM; verify its attachment separately.
            if item['name'].lower() == prefix(request) + '-os' and item['type'].lower() == 'microsoft.compute/disks':
                if metadata and (item.get('tags') or {}).get(OWNER) is not None:
                    preview.require(all((item.get('tags') or {}).get(key) == expected[key] for key in (OWNER, ENVIRONMENT, REPOSITORY)),
                                    'OS disk ownership differs from the preview; refusing mutation.')
                else:
                    continue  # Legacy disks have only attachment proof; never delete them by name after detachment.
            # Platform-installed Run Command extensions are children of the owned VM.
            if identifier.startswith((vm + '/extensions/', vm + '/runcommands/')):
                preview.require(parent_owned, 'An Azure child resource has no verified owned VM.')
                relevant.append(item)
                continue
            preview.require(identifier in ids,
                            'Unexpected resources occupy this preview namespace; refusing mutation.')
            preview.require(metadata and all((item.get('tags') or {}).get(key) == expected[key]
                                             for key in (OWNER, ENVIRONMENT, REPOSITORY)),
                            'Foreign or unmanaged Azure resources exist; refusing adoption or deletion.')
            relevant.append(item)
    return relevant


def validate_record(request, record, action):
    contract.fields(record, ('schemaVersion', 'ownerId', 'createdAt', 'expiresAt', 'request', 'destroyed', 'initialized',
                             *[key for key in ('access', 'deletion', 'automation', 'credential') if key in record]))
    preview.require(type(record['schemaVersion']) is int and record['schemaVersion'] == 1
                    and type(record['destroyed']) is bool and type(record['initialized']) is bool, 'Invalid Azure ownership metadata.')
    uuid.UUID(record['ownerId'])
    credentials.validate(request, record)
    timestamp(record['createdAt'])
    timestamp(record['expiresAt'])
    if 'access' in record:
        access.validate(request, record)
    if 'deletion' in record:
        contract.fields(record['deletion'], ('requestedAt', 'completedAt', 'reason'))
        preview.require(record['deletion']['reason'] in DELETION_REASONS, 'Invalid deletion reason.')
        for key in ('requestedAt', 'completedAt'):
            value = record['deletion'][key]
            preview.require(key == 'completedAt' and value is None or timestamp(value) is not None, 'Invalid deletion timestamp.')
    if 'automation' in record:
        validate_automation(record['request'], record['automation'])
    previous = contract.validate(record['request'])
    previous_target, target = contract.azure_target(previous), contract.azure_target(request)
    preview.require(previous['environmentId'] == request['environmentId'] and previous['provider'] == 'azure-vm', 'Azure ownership identity mismatch.')
    preview.require(previous['deliveries']['server']['repository'].lower() == request['deliveries']['server']['repository'].lower(),
                    'Azure ownership metadata belongs to another repository.')
    fixed = ('subscriptionId', 'resourceGroup') if record['destroyed'] or action == 'redeploy' else ('subscriptionId', 'resourceGroup', 'region', 'imageVersion', 'osProfile')
    preview.require(all(previous_target[key] == target[key] for key in fixed),
                    'Existing Azure previews cannot change location, OS image or ownership scope; reset before changing location/OS.')
    if not record['destroyed'] and action != 'redeploy':
        preview.require(previous['database'] == request['database'], 'Reset the Azure preview explicitly before changing databases.')
    if action not in ('deploy', 'redeploy'):
        preview.require(contract.images(previous) == contract.images(request) and previous_target == target
                        and previous.get('deploymentProfiles', []) == request.get('deploymentProfiles', []),
                        'Status/destroy requires the recorded Azure image and target selection.')


class Azure:
    """Actual Azure CLI boundary, with a private state blob and an exclusive provider lease."""
    def __init__(self, request, directory):
        self.request, self.directory = request, Path(directory)
        self.account = os.environ.get('AZURE_PREVIEW_STORAGE_ACCOUNT', '')
        self.container = os.environ.get('AZURE_PREVIEW_STORAGE_CONTAINER', 'previews')
        preview.require(re.fullmatch(r'[a-z0-9]{3,24}', self.account) and re.fullmatch(r'[a-z0-9][a-z0-9-]{1,61}[a-z0-9]', self.container),
                        'Configure a dedicated private Azure staging account/container.')
        self.blob = prefix(request) + '/lifecycle.json'
        self.lease = None
        actual = self.az('account', 'show')
        preview.require(actual['id'].lower() == request['target']['subscriptionId'].lower(), 'Azure login targets another subscription.')
        properties = self.az('storage', 'account', 'show', '--name', self.account,
                             '--resource-group', request['target']['resourceGroup'])
        preview.require(properties.get('allowBlobPublicAccess') is False and properties.get('allowSharedKeyAccess') is False,
                        'Staging must disable public blobs and shared-key authentication.')
        properties = self.storage('container', 'show')
        preview.require(properties['properties'].get('publicAccess') in (None, 'None', 'off'), 'The staging container must be private.')

    def az(self, *args, timeout=180):
        raw = command(['az', *args, '--subscription', self.request['target']['subscriptionId'], '--only-show-errors', '--output', 'json'], timeout=timeout)
        return json.loads(raw) if raw else None

    def storage(self, *args, **kwargs):
        container_option = '--name' if args[0] == 'container' else '--container-name'
        return self.az('storage', *args, '--account-name', self.account, container_option, self.container, '--auth-mode', 'login', **kwargs)

    def read(self):
        if not self.storage('blob', 'exists', '--name', self.blob)['exists']:
            return None
        path = self.directory / 'ownership.json'
        preview.private_write(path, '')
        self.storage('blob', 'download', '--name', self.blob, '--file', str(path), '--overwrite', 'true', '--no-progress')
        with path.open(encoding='utf-8') as file:
            return contract.parse(file.read(65537))

    def list_records(self):
        blobs = self.storage('blob', 'list', '--prefix', 'pv-', '--num-results', '1001')
        preview.require(isinstance(blobs, list) and len(blobs) <= 1000, 'Preview ownership inventory exceeds its bound.')
        records = []
        for blob in blobs:
            name = blob.get('name', '')
            if not re.fullmatch(r'pv-[0-9a-f]{20}/lifecycle\.json', name):
                continue
            path = self.directory / 'inventory.json'
            preview.private_write(path, '')
            self.storage('blob', 'download', '--name', name, '--file', str(path), '--overwrite', 'true', '--no-progress')
            with path.open(encoding='utf-8') as file:
                record = contract.parse(file.read(65537))
            request = contract.validate(record['request'])
            if any(request['target'].get(key) != self.request['target'][key] for key in ('subscriptionId', 'resourceGroup')):
                continue
            validate_record(request, record, 'status')
            preview.require(name == prefix(request) + '/lifecycle.json', 'Ownership blob differs from the recorded scope.')
            records.append({'prefix': prefix(request), 'record': record})
        return records

    @contextmanager
    def lease_blob(self, blob):
        lease = self.storage('blob', 'lease', 'acquire', '--blob-name', blob, '--lease-duration', '-1')
        try:
            yield lease
        finally:
            self.storage('blob', 'lease', 'release', '--blob-name', blob, '--lease-id', lease)

    @contextmanager
    def capacity(self):
        blob = '_preview-capacity.json'
        if not self.storage('blob', 'exists', '--name', blob)['exists']:
            path = self.directory / 'capacity.json'
            preview.private_write(path, '{"schemaVersion":1}\n')
            try:
                self.storage('blob', 'upload', '--name', blob, '--file', str(path), '--overwrite', 'false', '--no-progress')
            except RuntimeError:
                preview.require(self.storage('blob', 'exists', '--name', blob)['exists'], 'Capacity lock could not be initialized.')
        with self.lease_blob(blob):
            capacity.enforce(self.request, self.list_records(),
                             self.az('resource', 'list', '--resource-group', self.request['target']['resourceGroup']))
            yield

    def write(self, record, *, initial=False):
        path = self.directory / 'ownership.json'
        preview.private_write(path, json.dumps(record) + '\n')
        args = [] if initial else ['--lease-id', self.lease]
        self.storage('blob', 'upload', '--name', self.blob, '--file', str(path), '--overwrite', 'false' if initial else 'true', '--no-progress', *args)

    @contextmanager
    def lock(self):
        # Infinite lease avoids overlapping ARM mutations after runner termination or renewal loss.
        # Normal exit releases it; interrupted-run recovery explicitly breaks the lease after inspection.
        self.lease = self.storage('blob', 'lease', 'acquire', '--blob-name', self.blob, '--lease-duration', '-1')
        try:
            yield
        finally:
            self.storage('blob', 'lease', 'release', '--blob-name', self.blob, '--lease-id', self.lease)
            self.lease = None

    def resources(self, record):
        resources = self.az('resource', 'list', '--resource-group', self.request['target']['resourceGroup'])
        relevant = inspect_owned(self.request, record, resources)
        os_disk = next((r for r in resources if r['name'].lower() == prefix(self.request) + '-os'), None)
        if os_disk:
            properties = self.az('disk', 'show', '--ids', os_disk['id'])
            vm_id = resource_ids(self.request)['virtualMachine']
            owned_disk = any(r['id'].lower() == os_disk['id'].lower() for r in relevant)
            attached = (properties.get('managedBy') or '').lower()
            preview.require(owned_disk and not attached or any(r['id'].lower() == vm_id.lower() for r in relevant) and attached == vm_id.lower(),
                            'An unverified OS disk occupies this namespace; inspect the interrupted ARM deployment.')
        return relevant

    def provision(self, record):
        target = self.request['target']
        # A public throwaway key satisfies Azure's Linux provisioning API; SSH has no ingress.
        key = self.directory / 'unused-ssh-key'
        existing = any(r['id'].lower() == resource_ids(self.request)['virtualMachine'].lower() for r in self.resources(record))
        if existing:
            previous = self.az('vm', 'show', '--ids', resource_ids(self.request)['virtualMachine'])
            verify_identity(previous, record)
            public_key = previous['osProfile']['linuxConfiguration']['ssh']['publicKeys'][0]['keyData']
        else:
            command(['ssh-keygen', '-q', '-t', 'ed25519', '-N', '', '-f', str(key)])
            public_key = key.with_suffix('.pub').read_text().strip()
            key.unlink()
        parameters = {'location': target['region'], 'resourcePrefix': prefix(self.request), 'ownershipTags': tags(self.request, record),
                      'vmSize': target['vmSize'], 'imageVersion': target['imageVersion'], 'sshPublicKey': public_key,
                      'credentialIdentity': bool(record.get('credential', {}).get('principalId'))}
        path = self.directory / 'parameters.json'
        preview.private_write(path, json.dumps({'parameters': {k: {'value': v} for k, v in parameters.items()}}))
        self.az('deployment', 'group', 'create', '--name', prefix(self.request), '--resource-group', target['resourceGroup'],
                '--template-file', str(preview.ROOT / 'deploy/preview/azure/main.bicep'), '--parameters', '@' + str(path), timeout=1800)
        instance = self.az('vm', 'show', '--ids', resource_ids(self.request)['virtualMachine'])
        verify_vm(self.request, instance, record)
        vm_id, disk_id = resource_ids(self.request)['virtualMachine'], resource_ids(self.request)['osDisk']
        preview.require(all((instance.get('tags') or {}).get(key) == tags(self.request, record)[key]
                            for key in (OWNER, ENVIRONMENT, REPOSITORY)), 'Provisioned VM ownership differs from its record.')
        preview.require(instance['storageProfile']['osDisk']['managedDisk']['id'].lower() == disk_id.lower(), 'Unexpected OS disk identity.')
        disk = self.az('disk', 'show', '--ids', disk_id)
        preview.require((disk.get('managedBy') or '').lower() == vm_id.lower(), 'OS disk is not attached to the owned VM.')
        self.az('disk', 'update', '--ids', disk_id, '--set', 'tags=' + json.dumps({**(disk.get('tags') or {}), **tags(self.request, record)}))
        self.az('vm', 'start', '--ids', resource_ids(self.request)['virtualMachine'], timeout=600)

    def power(self):
        view = self.az('vm', 'get-instance-view', '--ids', resource_ids(self.request)['virtualMachine'])
        return next((s['code'] for s in view.get('instanceView', {}).get('statuses', []) if s['code'].startswith('PowerState/')), 'unknown')

    def metrics(self):
        try:
            response = self.az('monitor', 'metrics', 'list', '--resource', resource_ids(self.request)['virtualMachine'],
                               '--metric', 'Percentage CPU', 'CPU Credits Remaining', 'CPU Credits Consumed',
                               '--interval', 'PT1M', '--aggregation', 'Average')
            values = {}
            for metric in response.get('value', []):
                samples = [point for series in metric.get('timeseries', []) for point in series.get('data', [])
                           if point.get('average') is not None]
                if samples:
                    values[metric['name']['value']] = {'average': samples[-1]['average'], 'timestamp': samples[-1]['timeStamp']}
            return {'azureCompute': values, 'azureMetricsState': 'available' if values else 'pending'}
        except RuntimeError:
            # Azure Monitor can lag a newly provisioned VM; never fabricate a capacity result.
            return {'azureMetricsState': 'unavailable'}

    def transfer(self, expect_existing=False, connector=None, extension_configuration=None):
        bundle, checksum = bundle_images(self.request, self.directory)
        name = 'transfer/' + prefix(self.request) + '/' + uuid.uuid4().hex + '.tar.gz'
        try:
            self.storage('blob', 'upload', '--name', name, '--file', str(bundle), '--overwrite', 'false', '--no-progress')
            expires = (datetime.now(timezone.utc) + timedelta(minutes=30)).strftime('%Y-%m-%dT%H:%MZ')
            url = self.storage('blob', 'generate-sas', '--name', name, '--permissions', 'r', '--expiry', expires,
                               '--https-only', '--as-user', '--full-uri')
            return self.run_guest('deploy', url=url, checksum=checksum, expect_existing=expect_existing, connector=connector,
                                  **({'extension_configuration': extension_configuration} if extension_configuration else {}))
        finally:
            # Staged application bytes are private, temporary, and never become Actions artifacts.
            self.storage('blob', 'delete', '--name', name, '--delete-snapshots', 'include')

    def run_guest(self, action, *, url=None, checksum=None, expect_existing=False, connector=None, extension_configuration=None, script=None):
        record = self.read()
        protected = [{'name': 'BUNDLE_URL', 'value': url}] if url else []
        if connector:
            protected.append({'name': 'ACCESS_CONNECTOR', 'value': json.dumps(connector)})
        if extension_configuration:
            protected.append({'name': 'EXTENSION_CONFIGURATION',
                              'value': base64.b64encode(json.dumps(extension_configuration).encode()).decode()})
        if record.get('credential', {}).get('principalId') and script is None:
            verify_vm(self.request, self.az('vm', 'show', '--ids', resource_ids(self.request)['virtualMachine']), record)
            protected.append({'name': 'CREDENTIAL_CONTEXT', 'value': json.dumps(credentials.context(self.request, record))})
        properties = {'source': {'script': script if script is not None else guest_script(action, self.request, checksum, expect_existing)}, 'timeoutInSeconds': 1800, 'asyncExecution': False,
                      'parameters': [], 'protectedParameters': protected}
        if 'access' in record:
            properties['source']['script'] = properties['source']['script'].replace(' --request ', ' --access-owner ' + record['ownerId'] + ' --request ')
        path = self.directory / 'run-command.json'
        preview.private_write(path, json.dumps({'location': self.request['target']['region'],
                                              'tags': tags(self.request, self.read()), 'properties': properties}))
        endpoint = 'https://management.azure.com' + resource_ids(self.request)['virtualMachine'] + '/runCommands/preview-lifecycle?api-version=' + API
        try:
            self.az('rest', '--method', 'put', '--url', endpoint, '--body', '@' + str(path), timeout=1900)
            deadline = time.monotonic() + 1800
            while True:
                response = self.az('rest', '--method', 'get', '--url', endpoint + '&$expand=instanceView')
                view = response.get('properties', {}).get('instanceView', {})
                if view.get('executionState') in ('Succeeded', 'Failed', 'Canceled', 'TimedOut'):
                    break
                preview.require(time.monotonic() < deadline, 'Timed out waiting for the Azure guest lifecycle.')
                time.sleep(10)
            preview.require(view.get('executionState') == 'Succeeded' and view.get('exitCode') == 0,
                            'Guest lifecycle failed; inspect the protected VM and Azure Run Command status (no raw logs are exported).')
            lines = view.get('output', '').splitlines()
            marker = [line.removeprefix('AGENTSTRATION_RESULT=') for line in lines if line.startswith('AGENTSTRATION_RESULT=')]
            preview.require(len(marker) == 1, 'Guest returned no bounded lifecycle result.')
            value = json.loads(marker[0])
            if action == 'status' and script is None:
                health = [line.removeprefix('AGENTSTRATION_HEALTH=') for line in lines if line.startswith('AGENTSTRATION_HEALTH=')]
                preview.require(len(health) == 1, 'Guest returned no bounded container health snapshot.')
                value['health'] = json.loads(health[0])
            return value
        finally:
            path.unlink(missing_ok=True)
            # Discard the protected download parameter from the ARM resource after execution.
            self.az('rest', '--method', 'delete', '--url', endpoint)

    def reset(self, record):
        credentials.revoke(self, self.request, record)
        for kind in ('virtualMachine', 'networkInterface', 'publicIp', 'virtualNetwork', 'networkSecurityGroup', 'dataDisk', 'osDisk'):
            # Re-inspect every time: never delete a resource whose ownership changed.
            resources = self.resources(record)
            identifier = resource_ids(self.request)[kind]
            if any(r['id'].lower() == identifier.lower() for r in resources):
                api = API if kind == 'virtualMachine' else '2024-03-02' if kind in ('dataDisk', 'osDisk') else '2024-05-01'
                self.az('resource', 'delete', '--ids', identifier, '--api-version', api, timeout=900)
        # ARM may briefly list the last deleted disk. Do not report completion until inventory converges.
        deadline = time.monotonic() + 120
        while self.resources(record):
            preview.require(time.monotonic() < deadline, 'Reset deletions submitted but Azure inventory has not converged; run status, then retry explicit reset if needed.')
            time.sleep(5)
        credentials.remove(self, self.request, record)

    def closed_ingress(self):
        ids = resource_ids(self.request)
        vm = self.az('vm', 'show', '--ids', ids['virtualMachine'])
        verify_vm(self.request, vm, self.read())
        preview.require([item['id'].lower() for item in vm['networkProfile']['networkInterfaces']] == [ids['networkInterface'].lower()],
                        'The preview VM has an unexpected network interface.')
        nic = self.az('network', 'nic', 'show', '--ids', ids['networkInterface'])
        preview.require(nic.get('networkSecurityGroup', {}).get('id', '').lower() == ids['networkSecurityGroup'].lower(),
                        'The preview NIC has no verified ingress security group.')
        group = self.az('network', 'nsg', 'show', '--ids', ids['networkSecurityGroup'])
        inbound = [rule for rule in group.get('securityRules', []) if rule.get('direction') == 'Inbound']
        preview.require(any(all(rule.get(key) == value for key, value in {
            'priority': 100, 'access': 'Deny', 'protocol': '*', 'sourcePortRange': '*', 'destinationPortRange': '*',
            'sourceAddressPrefix': '*', 'destinationAddressPrefix': '*'}.items()) for rule in inbound)
                        and not any(rule.get('access') == 'Allow' and rule.get('priority', 0) <= 100 for rule in inbound),
                        'Observed Azure ingress does not deny all application and administration ports.')


def bundle_images(request, directory):
    """CI exports the exact registry index + attestations. No rebuild or credentials in the bundle."""
    extensions.trusted(request.get('extensions', {}))
    path = Path(directory) / 'bundle'
    path.mkdir(mode=0o700)
    preview.private_write(path / 'request.json', json.dumps(request) + '\n')
    for name, image in contract.images(request).items():
        if 'sourceSha' not in image:
            continue
        auth = os.environ.get('DOCKER_CONFIG')
        credentials = ['--src-authfile', str(Path(auth) / 'config.json')] if auth else []
        command(['skopeo', 'copy', '--all', '--preserve-digests', '--retry-times', '5', *credentials,
                 'docker://' + contract.images(request)[name]['reference'], 'oci-archive:' + str(path / (name + '.oci.tar'))], timeout=900)
    bundle = Path(directory) / 'transfer.tar.gz'
    with tarfile.open(bundle, 'w:gz') as archive:
        for file in sorted(path.iterdir()):
            archive.add(file, arcname='incoming/' + file.name)
        for relative in ('scripts/packaging/images.py', 'deploy/preview/compose.yml', 'deploy/preview/postgresql.yml',
                         'deploy/preview/postgresql.json', 'deploy/preview/azure/transport.json', 'deploy/preview/access.json'):
            archive.add(preview.ROOT / relative, arcname='tooling/' + relative)
        for identifier in request.get('extensions', {}):
            relative = 'deploy/images/extensions/' + identifier + '.json'
            # Carry canonical receipt data, never build files or scripts from the image source.
            component = request['extensions'][identifier]['component']
            raw = json.dumps({'schemaVersion': 1, **component}).encode()
            info = tarfile.TarInfo('tooling/' + relative)
            info.size, info.mode = len(raw), 0o600
            archive.addfile(info, io.BytesIO(raw))
        for file in sorted((preview.ROOT / 'scripts/preview').glob('*.py')):
            if not file.name.startswith('test_'):
                archive.add(file, arcname='tooling/scripts/preview/' + file.name)
        for file in sorted((preview.ROOT / 'scripts/preview/extension_deployments').glob('*.py')):
            archive.add(file, arcname='tooling/scripts/preview/extension_deployments/' + file.name)
        for file in sorted((preview.ROOT / 'deploy/preview/extensions').glob('*.json')):
            archive.add(file, arcname='tooling/deploy/preview/extensions/' + file.name)
    with bundle.open('rb') as stream:
        checksum = hashlib.file_digest(stream, 'sha256').hexdigest()
    return bundle, checksum


def guest_script(action, request, checksum=None, expect_existing=False):
    preview.require(action in ('deploy', 'status', 'destroy'), 'Unsupported guest operation.')
    encoded = base64.b64encode(json.dumps(request).encode()).decode()
    script = '#!/bin/bash\nset -euo pipefail\numask 077\n'
    if action == 'deploy':
        preview.require(isinstance(checksum, str) and re.fullmatch('[0-9a-f]{64}', checksum), 'Invalid bundle checksum.')
        script += '''cloud-init status --wait >/dev/null 2>&1
test -d /srv/agentstration-preview
mountpoint -q /srv/agentstration-preview
python3 - <<'DOWNLOAD'
import hashlib, os, pathlib, tarfile, urllib.request
root = pathlib.Path('/srv/agentstration-preview')
path = root / 'transfer.tar.gz'
try:
    with urllib.request.urlopen(os.environ.pop('BUNDLE_URL'), timeout=120) as response, path.open('wb') as output:
        while block := response.read(1024 * 1024):
            output.write(block)
    with path.open('rb') as stream:
        if hashlib.file_digest(stream, 'sha256').hexdigest() != 'CHECKSUM':
            raise ValueError('Bundle checksum mismatch')
    with tarfile.open(path) as archive:
        archive.extractall(root, filter='data')
except Exception:
    print('Private image transfer failed; no provider URL is logged.')
    raise SystemExit(1)
finally:
    path.unlink(missing_ok=True)
DOWNLOAD
unset BUNDLE_URL
'''.replace('CHECKSUM', checksum)
    if expect_existing:
        script += 'test -f /srv/agentstration-preview/azure-request.json\n'
        script += 'test -f /srv/agentstration-preview/state/' + request['environmentId'] + '/lifecycle.json\n'
    script += "printf '%s' '" + encoded + "' | base64 --decode > /srv/agentstration-preview/request.json\n"
    script += 'python3 /srv/agentstration-preview/tooling/scripts/preview/azure_host.py ' + action + ' --request /srv/agentstration-preview/request.json'
    if action == 'deploy':
        # Registry digest is checked in, not supplied by a workload/ref or mutable tag.
        image = preview.read_json(TRANSPORT)['registryImage']
        preview.require(re.fullmatch(r'docker.io/library/registry:3@sha256:[0-9a-f]{64}', image), 'Pin the public transfer registry image.')
        script += ' --registry-image ' + image
    script += '\n'
    if action == 'status':
        # Run current trusted health collection even when the existing guest tooling predates this feature.
        script += "python3 - <<'HEALTH'\n" + (preview.ROOT / 'scripts/preview/container_health.py').read_text()
        script += "\nprint('AGENTSTRATION_HEALTH=' + json.dumps(collect(" + repr('preview-' + request['environmentId']) + ', '
        script += repr(list(contract.images(request))) + "), separators=(',', ':')))\nHEALTH\n"
    if action == 'deploy':
        script += 'rm -f /srv/agentstration-preview/incoming/*.oci.tar\n'
    return script


def execute(action, request, client_factory=Azure, now=None, route_factory=access.Routes, extension_configuration=None,
            reset_before_deploy=False, deletion_reason='manual', automation_context=None, guard=None):
    with preview_mail.isolated_settings(os.environ) as mail_settings:
        value = _execute(action, request, client_factory, now, route_factory, extension_configuration,
                         reset_before_deploy, deletion_reason, automation_context, guard)
        return preview_mail.finish(value, request, action, mail_settings)


def _execute(action, request, client_factory, now, route_factory, extension_configuration,
             reset_before_deploy, deletion_reason, automation_context, guard):
    raw_configuration = os.environ.pop("PREVIEW_EXTENSION_CONFIGURATION", "") or "{}"
    contract.operation(action, request)
    preview.require(type(reset_before_deploy) is bool and (not reset_before_deploy or action == 'deploy'),
                    'Reset-before-deploy requires a deployment.')
    preview.require(deletion_reason in DELETION_REASONS, 'Invalid deletion reason.')
    if automation_context is not None:
        validate_automation(request, automation_context)
    settings = extensions.configuration(extension_configuration if extension_configuration is not None else raw_configuration,
                                        request.get("extensions", {})) if action == "deploy" else {}
    preview.require(request['provider'] == 'azure-vm' and request['registry'] == 'ghcr.io', 'Azure consumes private GHCR deliveries only.')
    if action == 'validate':
        return lifecycle.result(request, 'validated')
    started = time.monotonic()
    with tempfile.TemporaryDirectory(prefix='agentstration-azure-') as temporary:
        client = client_factory(request, temporary)
        with client.capacity() if action == 'deploy' else nullcontext():
            record = client.read()
            if action == 'deploy' and guard is None:
                profiles.recheck(request)
            preview.require(record is not None or guard is None or guard(None), 'Preview request no longer authorizes creation.')
            existing_record = record is not None
            resources = client.resources(record)
            if record is None:
                if action != 'deploy':
                    return azure_result(request, 'destroyed' if action == 'destroy' else 'absent', [])
                created = now or datetime.now(timezone.utc)
                record = {'schemaVersion': 1, 'ownerId': str(uuid.uuid4()), 'createdAt': created.isoformat(),
                          'expiresAt': (created + timedelta(hours=request['ttlHours'])).isoformat(), 'request': request, 'destroyed': False, 'initialized': False}
                client.write(record, initial=True)
            with client.lock():
                record = client.read()
                if action == 'deploy' and guard is None:
                    profiles.recheck(request)
                validate_record(request, record, 'redeploy' if reset_before_deploy else action)
                preview.require(guard is None or guard(record), 'Preview changed after reconciliation; no mutation was authorized.')
                resources = client.resources(record)
                if action == 'deploy':
                    if not reset_before_deploy and not record['destroyed']:
                        import extension_deployments
                        extension_deployments.require_preserving_change(record['request'], request)
                    if reset_before_deploy and existing_record and not record['destroyed']:
                        # Keep one provider lease across reset and recreation. Never deploy after a partial reset.
                        routes = route_factory(request, record, client.write, os.environ)
                        if routes:
                            routes.audit()
                        reset_owned(client, request, record, routes, 'redeploy', now)
                        resources = client.resources(record)
                    preview.require(record['destroyed'] or not record.get('deletion'),
                                    'A previous cleanup is incomplete; finish full reset before deploying.')
                    if record['destroyed']:
                        preview.require(not resources, 'A reset preview still has resources; finish reset before deploying.')
                        created = now or datetime.now(timezone.utc)
                        record.update(ownerId=str(uuid.uuid4()), createdAt=created.isoformat(), destroyed=False, initialized=False)
                        preview.require(not record.get('access', {}).get('tunnelId') and not record.get('access', {}).get('dnsId'),
                                        'Finish owned route teardown before resetting its owner.')
                        record.pop('access', None)
                        record.pop('deletion', None)
                        record.pop('automation', None)
                        record.pop('credential', None)
                    if automation_context is not None:
                        record['automation'] = automation_context
                    record['request'] = request
                    record['expiresAt'] = (datetime.fromisoformat(record['createdAt']) + timedelta(hours=request['ttlHours'])).isoformat()
                    client.write(record)
                    credentials.configure(client, request, record, os.environ)
                    routes = route_factory(request, record, client.write, os.environ)
                    try:
                        guest = {}
                        connector = routes.prepare() if routes else None
                        client.provision(record)
                        credentials.prepare(client, request, record)
                        if routes:
                            client.closed_ingress()
                            routes.stage()
                        guest = client.transfer(expect_existing=record['initialized'], **({'connector': connector} if connector else {}),
                                                **({'extension_configuration': settings} if settings else {}))
                        preview.require(guest['state'] == 'running', 'Azure guest did not confirm healthy exact-digest containers.')
                        if request.get('extensions'):
                            preview.require(guest.get('extensionsVerified') == list(request['extensions']),
                                            'Azure guest did not confirm every selected AEP enrollment.')
                        if request.get('deploymentProfiles'):
                            preview.require(guest.get('deploymentProfiles') == [item['guid'] for item in request['deploymentProfiles']]
                                and guest.get('bootstrapOutcome') == 'ready', 'Azure guest did not confirm the selected Bootstrap initialization.')
                        if 'credential' in record:
                            preview.require(guest.get('credentialPublished') is True, 'The guest did not confirm Key Vault password delivery.')
                        record['initialized'] = True
                        client.write(record)
                        url = None
                        if routes:
                            preview.require(guest.get('accessReady') is True, 'The guest did not confirm its protected connector.')
                            client.closed_ingress()
                            url = routes.publish()
                        value = azure_result(request, 'running', client.resources(record), record, guest)
                        value['url'] = url
                        value['metrics'].update(client.metrics())
                        value['metrics']['provisionAndDeploySeconds'] = round(time.monotonic() - started, 1)
                        return value
                    except Exception:
                        if routes and administration_available(request, guest):
                            try:
                                client.closed_ingress()
                                url = routes.publish(administration=True)
                                state = guest.get('state', 'unhealthy')
                                value = azure_result(request, 'drifted' if state == 'running' else state,
                                                     client.resources(record), record, guest)
                                value['url'] = url
                                return value
                            except Exception:
                                routes.withdraw()
                                raise
                        if routes:
                            routes.withdraw()
                        raise
                routes = route_factory(request, record, client.write, os.environ) if 'access' in record else None
                if action == 'destroy' and request['dataMode'] != 'reset' and routes:
                    routes.withdraw()
                if action == 'destroy' and request['dataMode'] == 'reset':
                    if not record['destroyed'] or resources or record.get('deletion', {}).get('completedAt', True) is None or routes and (routes.tunnel() or routes.dns_record()):
                        reset_owned(client, request, record, routes, deletion_reason, now)
                    return azure_result(request, 'destroyed', client.resources(record), record)
                if action == 'status' and (record['destroyed'] or record.get('deletion')):
                    route_remains = bool(routes and (routes.tunnel() or routes.dns_record()))
                    completed = not record.get('deletion') or record['deletion']['completedAt'] is not None
                    state = 'destroyed' if record['destroyed'] and completed and not resources and not route_remains else 'cleanup-pending'
                    return azure_result(request, state, resources, record)
                vm = resource_ids(request)['virtualMachine']
                present = any(r['id'].lower() == vm.lower() for r in resources)
                if not present:
                    if action == 'destroy' and routes:
                        routes.destroy()
                    return azure_result(request, 'stopped' if resources else 'absent', resources, record)
                power = client.power()
                guest = {}
                if power == 'PowerState/running':
                    guest = client.run_guest(action)
                    if action == 'status' and 'credential' in record:
                        slot, assignment = credentials.audit(client, request, record)
                        guest['credentialPublished'] = bool(guest.get('credentialPublished') is True and slot and assignment
                            and slot.get('properties', {}).get('attributes', {}).get('enabled') is True)
                if action == 'destroy':
                    client.az('vm', 'deallocate', '--ids', vm, timeout=900)
                    if routes:
                        routes.destroy()
                    return azure_result(request, 'stopped', resources, record, guest)
                value = azure_result(request, guest.get('state', 'stopped' if power == 'PowerState/deallocated' else 'provisioning'), resources, record, guest)
                if value['state'] == 'running' and request.get('deploymentProfiles') and (
                    value['deploymentProfiles'] != [item['guid'] for item in request['deploymentProfiles']]
                    or value['bootstrapOutcome'] != 'ready'):
                    value['state'] = 'drifted'
                if value['state'] == 'running' and 'credential' in record and guest.get('credentialPublished') is not True:
                    value['state'] = 'drifted'
                if routes and record['access']['verified'] and guest.get('accessReady') and (
                        value['state'] == 'running' or administration_available(request, guest)):
                    client.closed_ingress()
                    try:
                        value['url'] = routes.verify(administration=value['state'] != 'running')
                    except Exception:
                        routes.withdraw()
                        raise
                return value


def administration_available(request, guest):
    observed = guest.get('observedImages', {}).get('server')
    return (guest.get('administrationReady') is True and guest.get('accessReady') is True
            and isinstance(observed, str) and observed.endswith('@' + request['deliveries']['server']['digest']))


def azure_result(request, state, resources, record=None, guest=None):
    value = lifecycle.result(request, state)
    guest = guest or {}
    value.update(expiresAt=(record or {}).get('expiresAt'), observedImages=guest.get('observedImages', {}),
                 health=guest.get('health', {}),
                 providerResourceIds={'subscription': request['target']['subscriptionId'], 'resourceGroup': request['target']['resourceGroup'],
                                      'resources': [r['id'] for r in resources]},
                 metrics={k: guest[k] for k in ('guestOperationSeconds', 'memoryAvailableKiB') if k in guest})
    value['deploymentProfiles'] = guest.get('deploymentProfiles', [])
    value['bootstrapOutcome'] = guest.get('bootstrapOutcome', 'not-confirmed')
    value['administrationReady'] = guest.get('administrationReady') is True
    value['applicationReady'] = guest.get('applicationReady') is True
    value['deletion'] = (record or {}).get('deletion')
    if record and 'credential' in record:
        value['bootstrapCredentialPublished'] = guest.get('credentialPublished') is True
    if record and 'credential' in record and guest.get('credentialPublished') is True and state not in ('destroyed', 'absent', 'cleanup-pending'):
        value['bootstrapCredential'] = credentials.public(request, record)
    if record and 'access' in record:
        value['providerResourceIds']['cloudflare'] = {key: record['access'][key] for key in ('accountId', 'zoneId', 'tunnelId', 'dnsId')}
    # Only the caller that completed fresh protection checks may set a public URL.
    return value
