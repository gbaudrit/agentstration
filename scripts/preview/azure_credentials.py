"""Optional Key Vault delivery owned by the external Azure preview adapter."""
import base64
import json
from pathlib import Path
import re
import uuid

import contract
import credential_host
import preview

ARM_API = '2023-07-01'
ROLE_API = '2022-04-01'
OFFICER = 'b86a8fe4-44ce-4948-aee5-eccb2c155cd7'
PLACEHOLDER = 'Preview credential unavailable; use only a successfully published deployment.'


def vault_name(value):
    preview.require(isinstance(value, str) and re.fullmatch(r'[a-z][a-z0-9-]{1,22}[a-z0-9]', value)
                    and '--' not in value, 'Invalid optional preview Key Vault name.')
    return value


def vault_id(request, name):
    target = request['target']
    return '/subscriptions/' + target['subscriptionId'] + '/resourceGroups/' + target['resourceGroup'] + '/providers/Microsoft.KeyVault/vaults/' + vault_name(name)


def validate(request, record):
    value = record.get('credential')
    if value is None:
        return
    contract.fields(value, ('vaultName', 'vaultId', 'secretName', 'principalId'))
    preview.require(value['vaultId'] == vault_id(request, value['vaultName'])
                    and value['secretName'] == credential_host.secret_name(request['environmentId'], record['ownerId']),
                    'Credential ownership differs from this preview installation.')
    if value['principalId'] is not None:
        preview.require(str(uuid.UUID(value['principalId'])) == value['principalId'], 'Invalid credential principal.')


def configure(client, request, record, environment):
    name = environment.get('AZURE_PREVIEW_KEY_VAULT', '')
    if name:
        vault_name(name)
    if 'credential' in record:
        preview.require(not name or name == record['credential']['vaultName'],
                        'Reset explicitly before changing the preview credential vault.')
        return
    if not name or not request.get('deploymentProfiles'):
        return
    identifier = vault_id(request, name)
    vault = client.az('resource', 'show', '--ids', identifier, '--api-version', ARM_API)
    properties = vault.get('properties', {})
    preview.require(vault['id'].lower() == identifier.lower() and properties.get('enableRbacAuthorization') is True
                    and properties.get('enableSoftDelete') is True
                    and properties.get('vaultUri') == 'https://' + name + '.vault.azure.net/',
                    'The optional preview credential vault must use Azure RBAC, soft delete and the expected public-cloud endpoint.')
    record['credential'] = {'vaultName': name, 'vaultId': identifier,
                            'secretName': credential_host.secret_name(request['environmentId'], record['ownerId']), 'principalId': None}
    validate(request, record)
    client.write(record)


def context(request, record):
    validate(request, record)
    value = record['credential']
    result = {key: value[key] for key in ('vaultName', 'secretName', 'principalId')}
    result.update(ownerId=record['ownerId'], environmentId=request['environmentId'])
    return credential_host.validate_context(result, request['environmentId'])


def secret_id(record):
    value = record['credential']
    return value['vaultId'] + '/secrets/' + value['secretName']


def role_id(record):
    scope = secret_id(record)
    return scope + '/providers/Microsoft.Authorization/roleAssignments/' + str(uuid.uuid5(uuid.NAMESPACE_URL, scope + '/' + record['credential']['principalId']))


def optional(client, identifier, api):
    try:
        return client.az('rest', '--method', 'get', '--url', 'https://management.azure.com' + identifier + '?api-version=' + api)
    except RuntimeError as error:
        # Only a definite absence is idempotent. Authentication/transport failures stay fatal.
        codes = {code.strip() for group in re.findall(r'\[([A-Za-z0-9_., ]+)\]', str(error)) for code in group.split(',')}
        if codes & {'ResourceNotFound', 'SecretNotFound', 'RoleAssignmentNotFound'}:
            return None
        raise


def owned_tags(request, record):
    return {'preview-owner': record['ownerId'], 'preview-environment': request['environmentId']}


def put_slot(client, request, record):
    body = {'tags': owned_tags(request, record), 'properties': {'value': PLACEHOLDER, 'attributes': {'enabled': False}}}
    # ARM never returns secret values; this payload is a public disabled placeholder.
    client.az('rest', '--method', 'put', '--url', 'https://management.azure.com' + secret_id(record) + '?api-version=' + ARM_API,
              '--body', json.dumps(body))


def audit(client, request, record):
    validate(request, record)
    slot = optional(client, secret_id(record), ARM_API)
    if slot is not None:
        preview.require(slot['id'].lower() == secret_id(record).lower()
                        and all(slot.get('tags', {}).get(k) == v for k, v in owned_tags(request, record).items()),
                        'A foreign credential slot occupies this preview namespace.')
    principal = record['credential']['principalId']
    assignment = optional(client, role_id(record), ROLE_API) if principal else None
    if assignment is not None:
        properties = assignment['properties']
        preview.require(properties.get('scope', '').lower() == secret_id(record).lower()
                        and properties.get('principalId') == principal
                        and properties.get('roleDefinitionId', '').lower().endswith('/' + OFFICER),
                        'A foreign credential role occupies this preview namespace.')
    return slot, assignment


def guard_script(request, record):
    source = base64.b64encode(Path(credential_host.__file__).read_bytes()).decode()
    images = preview.read_json(preview.ROOT / 'deploy/preview/access.json')
    return ("#!/bin/bash\nset -euo pipefail\npython3 - <<'GUARD'\nimport base64\nexec(base64.b64decode('" + source
            + "'))\ninstall_guard(" + repr(record['ownerId']) + ', ' + repr(images)
            + ")\nprint('AGENTSTRATION_RESULT={\"guardReady\":true}')\nGUARD\n")


def prepare(client, request, record):
    from azure import resource_ids
    if 'credential' not in record:
        return
    audit(client, request, record)
    # Existing untrusted containers must be fenced before any identity receives a role.
    preview.require(client.run_guest('status', script=guard_script(request, record)).get('guardReady') is True,
                    'The VM did not confirm container metadata isolation.')
    value = record['credential']
    instance = client.az('vm', 'show', '--ids', resource_ids(request)['virtualMachine'])
    if value['principalId'] is None:
        preview.require((instance.get('identity') or {}).get('type') in (None, 'None'), 'An unrecorded VM identity is present.')
        identity = client.az('vm', 'identity', 'assign', '--ids', resource_ids(request)['virtualMachine'])
        principal = identity['systemAssignedIdentity']
        preview.require(str(uuid.UUID(principal)) == principal, 'Azure returned an invalid system identity.')
        value['principalId'] = principal
        client.write(record)
    else:
        preview.require(instance.get('identity', {}).get('type') == 'SystemAssigned'
                        and instance['identity'].get('principalId') == value['principalId'], 'Preview credential identity changed.')
    slot, assignment = audit(client, request, record)
    if slot is None:
        put_slot(client, request, record)
    if assignment is None:
        body = {'properties': {'principalId': value['principalId'], 'principalType': 'ServicePrincipal',
                               'roleDefinitionId': '/subscriptions/' + request['target']['subscriptionId'] + '/providers/Microsoft.Authorization/roleDefinitions/' + OFFICER}}
        client.az('rest', '--method', 'put', '--url', 'https://management.azure.com' + role_id(record) + '?api-version=' + ROLE_API,
                  '--body', json.dumps(body))
    slot, assignment = audit(client, request, record)
    preview.require(slot is not None and assignment is not None, 'Credential provisioning was not confirmed.')


def remove(client, request, record):
    if 'credential' not in record:
        return
    slot, assignment = audit(client, request, record)
    # The caller has already removed the VM. Replace the latest version with a
    # disabled public marker before DELETE, whose data-plane response can echo it.
    # The generated password never traverses the CI boundary, including cleanup.
    if slot is not None:
        put_slot(client, request, record)
        client.az('keyvault', 'secret', 'delete', '--vault-name', record['credential']['vaultName'],
                  '--name', record['credential']['secretName'], '--query', '{id:id}')
    if assignment is not None:
        client.az('rest', '--method', 'delete', '--url', 'https://management.azure.com' + role_id(record) + '?api-version=' + ROLE_API)
    preview.require(optional(client, secret_id(record), ARM_API) is None
                    and (not record['credential']['principalId'] or optional(client, role_id(record), ROLE_API) is None),
                    'Credential cleanup is incomplete; retry owned cleanup.')


def revoke(client, request, record):
    if 'credential' not in record:
        return
    _, assignment = audit(client, request, record)
    if assignment is not None:
        # Revoke while the VM principal still exists, so conditional delegation
        # can verify its ServicePrincipal type even after a partial cleanup retry.
        client.az('rest', '--method', 'delete', '--url', 'https://management.azure.com' + role_id(record) + '?api-version=' + ROLE_API)
        preview.require(optional(client, role_id(record), ROLE_API) is None, 'Credential role revocation is incomplete.')


def public(request, record):
    validate(request, record)
    value = record['credential']
    return {'vaultName': value['vaultName'], 'secretName': value['secretName'],
            'portalUrl': 'https://portal.azure.com/#resource' + value['vaultId'] + '/secrets'}


def validate_public(request, value):
    contract.fields(value, ('vaultName', 'secretName', 'portalUrl'))
    preview.require(request['provider'] == 'azure-vm' and re.fullmatch(re.escape('pv-' + request['environmentId'] + '-') + r'[0-9a-f]{32}-admin-password', value['secretName'])
                    and value['portalUrl'] == 'https://portal.azure.com/#resource' + vault_id(request, value['vaultName']) + '/secrets',
                    'Invalid public preview credential reference.')
    return value
