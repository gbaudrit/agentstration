"""Offline ownership, host isolation, direct delivery and credential-free feedback."""
import copy
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
import urllib.error
from unittest.mock import patch

import azure
import azure_credentials as credentials
import azure_host
import credential_host
import key_vault_setup
import preview
import preview_feedback
from test_azure import Cloud, azure_request

OWNER = '00000000-0000-4000-8000-000000000020'
PRINCIPAL = '00000000-0000-4000-8000-000000000030'
GUID = '2e65e8a4-0f73-49b6-ae24-636a65d7e793'


def request():
    return azure_request(deployment_profiles=[{'guid': GUID, 'settingsSha256': 'a' * 64, 'contentSha256': 'b' * 64}])


class Vault:
    def __init__(self):
        self.request = request()
        self.record = {'ownerId': OWNER}
        self.entries = {}
        self.calls = []
        self.identity = {'type': 'None'}
        self.guard_ready = True
        self.rbac = True

    def write(self, record):
        self.record = copy.deepcopy(record)

    def run_guest(self, operation, **kwargs):
        self.calls.append(('guard', operation))
        self.script = kwargs['script']
        return {'guardReady': self.guard_ready}

    def az(self, *args, **kwargs):
        self.calls.append(args)
        if args[:2] == ('resource', 'show'):
            identifier = args[args.index('--ids') + 1]
            return {'id': identifier, 'properties': {'enableRbacAuthorization': self.rbac, 'enableSoftDelete': True,
                     'vaultUri': 'https://preview-vault.vault.azure.net/'}}
        if args[:2] == ('vm', 'show'):
            return {'identity': copy.deepcopy(self.identity)}
        if args[:3] == ('vm', 'identity', 'assign'):
            self.identity = {'type': 'SystemAssigned', 'principalId': PRINCIPAL}
            return {'systemAssignedIdentity': PRINCIPAL}
        if args[:3] == ('keyvault', 'secret', 'delete'):
            identifier = credentials.secret_id(self.record)
            assert self.entries[identifier]['properties']['value'] == credentials.PLACEHOLDER
            del self.entries[identifier]
            return {'id': 'public-deleted-slot'}
        if args[:2] == ('rest', '--method'):
            method, url = args[2], args[args.index('--url') + 1]
            identifier = url.removeprefix('https://management.azure.com').split('?')[0]
            if method == 'get':
                if identifier not in self.entries:
                    raise RuntimeError('Azure command failed [ResourceNotFound]')
                value = copy.deepcopy(self.entries[identifier])
                value.get('properties', {}).pop('value', None)  # ARM metadata API never returns values.
                return value
            if method == 'put':
                value = json.loads(args[args.index('--body') + 1])
                if '/roleAssignments/' in identifier:
                    value['properties']['scope'] = identifier.split('/providers/Microsoft.Authorization/')[0]
                value['id'] = identifier
                self.entries[identifier] = value
                return copy.deepcopy(value)
            if method == 'delete':
                self.entries.pop(identifier, None)
                return None
        raise AssertionError(args)

    def configure(self):
        credentials.configure(self, self.request, self.record, {'AZURE_PREVIEW_KEY_VAULT': 'preview-vault'})

    def prepare(self):
        self.configure()
        credentials.prepare(self, self.request, self.record)


class CredentialTests(unittest.TestCase):
    def test_provider_requires_publication_receipt_preserves_slot_and_resets_owned_resources(self):
        class Provider(Cloud, Vault):
            def __init__(self):
                Cloud.__init__(self)
                self.entries = {}
                self.calls = []
                self.identity = {'type': 'None'}
                self.guard_ready = self.rbac = self.published = True

            def az(self, *args, **kwargs):
                if args[:2] == ('resource', 'delete'):
                    identifier = args[args.index('--ids') + 1]
                    self.calls.append(('delete-owned-resource', identifier))
                    self.items = [i for i in self.items if i['id'] != identifier]
                    if identifier.endswith('-vm'):
                        self.identity = {'type': 'None'}
                    return None
                return Vault.az(self, *args, **kwargs)

            def run_guest(self, action, **kwargs):
                if kwargs.get('script'):
                    return Vault.run_guest(self, action, **kwargs)
                return {**Cloud.run_guest(self, action), 'credentialPublished': self.published,
                        'deploymentProfiles': [GUID], 'bootstrapOutcome': 'ready'}

            def transfer(self, **kwargs):
                value = Cloud.transfer(self, **kwargs)
                return {**value, 'credentialPublished': self.published,
                        'deploymentProfiles': [GUID], 'bootstrapOutcome': 'ready'}

            def reset(self, record):
                azure.Azure.reset(self, record)

        cloud = Provider()
        value = request()
        with patch.dict(os.environ, {'AZURE_PREVIEW_KEY_VAULT': 'preview-vault'}):
            call = lambda action, **kwargs: azure.execute(action, value, cloud.factory, guard=lambda _:True,
                                                          route_factory=lambda *_:None, **kwargs)
            cloud.published = False
            with self.assertRaisesRegex(ValueError, 'password delivery'):
                call('deploy')
            self.assertFalse(cloud.record['initialized'])
            old = copy.deepcopy(cloud.record['credential'])
            cloud.published = True
            result = call('deploy')
            self.assertEqual('running', result['state'])
            self.assertEqual(old, cloud.record['credential'])
            self.assertIn('bootstrapCredential', result)
            slot = cloud.entries[credentials.secret_id(cloud.record)]
            slot['properties']['attributes']['enabled'] = True
            self.assertEqual('running', call('status')['state'])
            slot['properties']['attributes']['enabled'] = False
            status = call('status')
            self.assertEqual('drifted', status['state'])
            self.assertFalse(status['bootstrapCredentialPublished'])
            self.assertNotIn('bootstrapCredential', status)
            # A reset must delete the VM before replacing/deleting the retired secret.
            value['dataMode'] = 'reset'
            cloud.calls = []
            destroyed = call('destroy')
            self.assertEqual('destroyed', destroyed['state'])
            removed_vm = next(i for i,c in enumerate(cloud.calls) if c[0] == 'delete-owned-resource' and c[1].endswith('-vm'))
            deleted_secret = next(i for i,c in enumerate(cloud.calls) if c[:3] == ('keyvault','secret','delete'))
            self.assertLess(removed_vm, deleted_secret)
            value['dataMode'] = 'preserve'
            call('deploy')
            self.assertNotEqual(old['secretName'], cloud.record['credential']['secretName'])

    def test_disabled_and_non_bootstrap_previews_do_not_touch_azure(self):
        cloud = Vault()
        credentials.configure(cloud, cloud.request, cloud.record, {})
        credentials.configure(cloud, azure_request(), cloud.record, {'AZURE_PREVIEW_KEY_VAULT': 'preview-vault'})
        credentials.prepare(cloud, cloud.request, cloud.record)
        self.assertEqual([], cloud.calls)
        self.assertNotIn('credential', cloud.record)

    def test_vault_scope_rbac_and_public_reference_are_validated(self):
        for name in ('https://attacker.invalid', 'x\n', 'other--vault', ''):
            with self.subTest(name=name), self.assertRaises(ValueError):
                credentials.vault_name(name)
        cloud = Vault()
        cloud.rbac = False
        with self.assertRaises(ValueError):
            cloud.configure()
        self.assertNotIn('credential', cloud.record)
        cloud.rbac = True
        cloud.configure()
        with self.assertRaises(ValueError):
            credentials.configure(cloud, cloud.request, cloud.record, {'AZURE_PREVIEW_KEY_VAULT': 'different-vault'})
        value = credentials.public(cloud.request, cloud.record)
        credentials.validate_public(cloud.request, value)
        with self.assertRaises(ValueError):
            credentials.validate_public(cloud.request, {**value, 'portalUrl': 'https://attacker.invalid'})
        changed = copy.deepcopy(cloud.record)
        changed['ownerId'] = PRINCIPAL
        with self.assertRaises(ValueError):
            credentials.validate(cloud.request, changed)

    def test_guard_precedes_identity_and_only_one_owned_secret_role_is_granted(self):
        cloud = Vault()
        cloud.prepare()
        index = lambda predicate: next(i for i, call in enumerate(cloud.calls) if predicate(call))
        self.assertLess(index(lambda c: c[0] == 'guard'), index(lambda c: c[:3] == ('vm', 'identity', 'assign')))
        assignment = cloud.entries[credentials.role_id(cloud.record)]['properties']
        self.assertEqual(credentials.secret_id(cloud.record), assignment['scope'])
        self.assertEqual(PRINCIPAL, assignment['principalId'])
        self.assertTrue(assignment['roleDefinitionId'].endswith('/' + credentials.OFFICER))
        # Preserving deployment must not replace an already published password with a placeholder.
        cloud.entries[credentials.secret_id(cloud.record)]['properties']['value'] = 'existing-private-password'
        cloud.calls = []
        credentials.prepare(cloud, cloud.request, cloud.record)
        self.assertFalse(any(c[:3] == ('rest', '--method', 'put') for c in cloud.calls))

    def test_missing_guard_or_foreign_slot_or_role_never_grants_access(self):
        cloud = Vault()
        cloud.configure()
        cloud.guard_ready = False
        with self.assertRaises(ValueError):
            credentials.prepare(cloud, cloud.request, cloud.record)
        self.assertFalse(any(c[:3] == ('vm', 'identity', 'assign') for c in cloud.calls))
        for target in ('slot', 'role'):
            cloud = Vault()
            cloud.prepare()
            if target == 'slot':
                cloud.entries[credentials.secret_id(cloud.record)]['tags']['preview-owner'] = 'foreign'
            else:
                cloud.entries[credentials.role_id(cloud.record)]['properties']['scope'] = cloud.record['credential']['vaultId']
            cloud.calls = []
            with self.subTest(target=target), self.assertRaises(ValueError):
                credentials.prepare(cloud, cloud.request, cloud.record)
            self.assertFalse(any(c[:3] == ('rest', '--method', 'put') for c in cloud.calls))

    def test_soft_delete_replaces_latest_value_before_delete_and_removes_assignment_idempotently(self):
        cloud = Vault()
        cloud.prepare()
        cloud.entries[credentials.secret_id(cloud.record)]['properties']['value'] = 'private-password-not-for-ci'
        cloud.calls = []
        credentials.remove(cloud, cloud.request, cloud.record)
        self.assertEqual({}, cloud.entries)
        calls = json.dumps(cloud.calls)
        self.assertNotIn('private-password-not-for-ci', calls)
        self.assertNotIn('purge', calls)
        writes = [i for i,c in enumerate(cloud.calls) if c[:3] == ('rest', '--method', 'put')]
        deletion = next(i for i,c in enumerate(cloud.calls) if c[:3] == ('keyvault', 'secret', 'delete'))
        self.assertLess(writes[0], deletion)
        credentials.remove(cloud, cloud.request, cloud.record)

    def test_identity_is_accepted_only_when_it_matches_recorded_credential_principal(self):
        value = request()
        vm = {'identity': {'type': 'SystemAssigned', 'principalId': PRINCIPAL}, 'location': 'westeurope',
              'hardwareProfile': {'vmSize': 'Standard_B2ms'}, 'storageProfile': {'imageReference': {'version': value['target']['imageVersion']}}}
        cloud = Vault()
        cloud.prepare()
        azure.verify_vm(value, vm, cloud.record)
        with self.assertRaises(ValueError):
            azure.verify_vm(value, vm)
        vm['identity']['principalId'] = OWNER
        with self.assertRaises(ValueError):
            azure.verify_vm(value, vm, cloud.record)

    def test_host_publishes_directly_and_keeps_only_a_private_receipt(self):
        cloud = Vault()
        cloud.prepare()
        context = credentials.context(cloud.request, cloud.record)
        password = 'public-disposable-test-password-Aa1!'
        with tempfile.TemporaryDirectory() as temporary, patch.object(credential_host, 'verify_guard'), \
                patch.object(credential_host, 'exchange') as exchange:
            root = Path(temporary)
            directory = root / 'state' / cloud.request['environmentId']
            directory.mkdir(parents=True)
            (directory / 'server-configuration.json').write_text(json.dumps({'Agentstration': {'Bootstrap': {'Secrets': {'AdminPassword': password}}}}))
            uri = 'https://preview-vault.vault.azure.net/secrets/' + context['secretName']
            exchange.side_effect = [{'access_token': 'private-token-fixture'}, {'id': uri + '/' + 'a' * 32, 'value': password}]
            self.assertTrue(credential_host.publish(context, cloud.request['environmentId'], root))
            self.assertIn('169.254.169.254', exchange.call_args_list[0].args[0])
            self.assertEqual(password, exchange.call_args_list[1].args[2]['value'])
            self.assertTrue(credential_host.published(context, cloud.request['environmentId'], root))
            receipt = root / 'credential-publication.json'
            self.assertEqual(0o600, receipt.stat().st_mode & 0o777)
            self.assertNotIn(password, receipt.read_text())
            self.assertNotIn('private-token-fixture', receipt.read_text())
            self.assertFalse(credential_host.published({**context, 'principalId': OWNER}, cloud.request['environmentId'], root))
            token_url = exchange.call_args_list[0].args[0]
            exchange.side_effect = [urllib.error.HTTPError(token_url, 400, 'identity pending', {}, None),
                                   {'access_token': 'private-token-fixture'}, {'id': uri + '/' + 'b' * 32}]
            with patch.object(credential_host.time, 'sleep') as sleep:
                self.assertTrue(credential_host.publish(context, cloud.request['environmentId'], root))
                sleep.assert_called_once_with(5)
            exchange.side_effect = urllib.error.HTTPError(token_url, 403, 'pending', {}, None)
            with patch.object(credential_host.time, 'monotonic', side_effect=[0, 601]), patch.object(credential_host.time, 'sleep') as sleep:
                with self.assertRaisesRegex(RuntimeError, 'publication failed'):
                    credential_host.publish(context, cloud.request['environmentId'], root)
                sleep.assert_not_called()
            (directory / 'server-configuration.json').write_text('{}')
            self.assertFalse(credential_host.published(context, cloud.request['environmentId'], root))
            with self.assertRaisesRegex(ValueError, 'unavailable'):
                credential_host.publish(context, cloud.request['environmentId'], root)
            result = azure.azure_result(cloud.request, 'running', [], cloud.record, {'credentialPublished': True})
            result['url'] = 'https://dev-example.agentstration.cloud'
            feedback = preview_feedback.completed(result, 'deploy', 'owner/repo', '', cloud.request)
            self.assertIn('Retrieve the Bootstrap password', feedback)
            self.assertIn(context['secretName'], feedback)
            self.assertNotIn(password, json.dumps(result) + feedback)
            self.assertNotIn('bootstrapCredential', azure.azure_result(cloud.request, 'running', [], cloud.record))
            self.assertNotIn('bootstrapCredential', azure.azure_result(cloud.request, 'destroyed', [], cloud.record, {'credentialPublished': True}))
            failed = azure.azure_result(cloud.request, 'drifted', [], cloud.record, {'administrationReady':True, 'applicationReady':True})
            failed['url'] = result['url']
            text = preview_feedback.completed(failed, 'deploy', 'owner/repo', '', cloud.request)
            self.assertIn('password delivery incomplete', text)
            self.assertNotIn('execution remains fenced', text)

    def test_real_guest_lifecycle_delivers_after_private_preparation_and_preserves_administration_on_delivery_failure(self):
        from test_administration_access import failed_guest
        cloud = Vault()
        cloud.prepare()
        context = credentials.context(cloud.request, cloud.record)
        passwords = []
        def publish(value, environment_id, root):
            self.assertEqual(context, value)
            config = json.loads((root / 'state' / environment_id / 'server-configuration.json').read_text())
            passwords.append(config['Agentstration']['Bootstrap']['Secrets']['AdminPassword'])
            return True
        with patch.object(credential_host, 'verify_guard'), patch.object(credential_host, 'publish', side_effect=publish) as delivered, \
                patch.object(credential_host, 'published', return_value=True):
            result, _, _ = failed_guest(cloud.request, credential_context=context)
            delivered.assert_called_once()
            self.assertTrue(result['credentialPublished'])
            self.assertTrue(result['accessReady'])
            self.assertTrue(passwords and passwords[0] != 'admin')
            self.assertNotIn(passwords[0], json.dumps(result))
        with patch.object(credential_host, 'verify_guard'), patch.object(credential_host, 'publish', side_effect=RuntimeError('disposable failure')), \
                patch.object(credential_host, 'published', return_value=False):
            result, _, _ = failed_guest(cloud.request, credential_context=context)
            self.assertFalse(result['credentialPublished'])
            self.assertTrue(result['administrationReady'])
            self.assertTrue(result['accessReady'])

    def test_guard_must_be_first_and_container_privilege_cannot_bypass_it(self):
        def output(stdout):
            return subprocess.CompletedProcess([], 0, stdout=stdout)
        deny = '-N DOCKER-USER\n-A DOCKER-USER -d 169.254.169.254/32 -j DROP\n'
        forward = '-A FORWARD -j DOCKER-USER\n'
        with patch.object(credential_host.subprocess, 'run', side_effect=[output(deny), output(forward), output('')]):
            credential_host.verify_guard()
        with patch.object(credential_host.subprocess, 'run', return_value=output('-A DOCKER-USER -j ACCEPT\n' + deny)), self.assertRaises(ValueError):
            credential_host.verify_guard()
        for host in ({'NetworkMode':'host'}, {'Privileged':True}, {'CapAdd':['NET_ADMIN']}, {'CapAdd':['CAP_NET_ADMIN']}, {'CapAdd':['SYS_MODULE']}, {'PidMode':'host'}):
            with self.subTest(host=host), patch.object(credential_host.subprocess, 'run', side_effect=[output(deny), output(forward), output('container'), output(json.dumps([{'HostConfig': host}]))]), self.assertRaises(ValueError):
                credential_host.verify_guard()
        self.assertIsNone(credential_host.NoRedirect().redirect_request(None))

    def test_setup_renders_vault_only_delegation_and_no_secret_value_reads(self):
        with tempfile.TemporaryDirectory() as temporary:
            output = Path(temporary)
            assignments = key_vault_setup.render(request()['target']['subscriptionId'], 'previews', 'preview-vault', PRINCIPAL, output)
            self.assertTrue(all('/vaults/preview-vault/providers/Microsoft.Authorization/' in a['url'] for a in assignments))
            role = json.loads((output / 'credential-slot-role.json').read_text())
            self.assertEqual(['Microsoft.KeyVault/vaults/secrets/delete'], role['DataActions'])
            self.assertNotIn('Microsoft.Authorization/roleAssignments/write', role['Actions'])
            delegation = json.loads((output / 'delegation-assignment.json').read_text())['properties']
            self.assertEqual('2.0', delegation['conditionVersion'])
            self.assertIn('@Request[', delegation['condition'])
            self.assertIn('@Resource[', delegation['condition'])
            self.assertIn(credentials.OFFICER, delegation['condition'])
            self.assertIn('ServicePrincipal', delegation['condition'])


if __name__ == '__main__':
    unittest.main()
