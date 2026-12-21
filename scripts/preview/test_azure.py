"""Offline Azure boundaries: ownership, retries, credential isolation and guest delegation."""
import copy
from contextlib import contextmanager
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import azure
import azure_host
import contract
import lifecycle
from test_contract import request


def azure_request(**kwargs):
    return request(provider='azure-vm', target={'subscriptionId': '00000000-0000-4000-8000-000000000001',
                   'resourceGroup': 'previews', 'region': 'westeurope', 'vmSize': 'Standard_B2ms', 'imageVersion': '24.04.202511120'}, **kwargs)


class Cloud:
    def __init__(self):
        self.record = None
        self.items = []
        self.effects = []
        self.running = False
        self.fail_transfer = False
        self.leased = False

    def factory(self, value, directory):
        self.request = value
        return self

    def read(self):
        return copy.deepcopy(self.record)

    def resources(self, record):
        return azure.inspect_owned(self.request, record, copy.deepcopy(self.items))

    def write(self, record, initial=False):
        if not initial and not self.leased:
            raise AssertionError('Writes must hold the provider lease')
        self.record = copy.deepcopy(record)

    @contextmanager
    def capacity(self):
        yield

    @contextmanager
    def lock(self):
        if self.leased:
            raise ValueError('Another operation holds the lease')
        self.leased = True
        try:
            yield
        finally:
            self.leased = False

    def provision(self, record):
        self.effects.append('provision')
        identifiers = azure.resource_ids(self.request).values()
        other = [item for item in self.items if item['id'] not in identifiers]
        self.items = other + [{'id': identifier, 'name': identifier.rsplit('/', 1)[1], 'tags': azure.tags(self.request, record),
                              'type': 'Microsoft.Compute/disks' if identifier.endswith(('-os', '-data')) else 'fixture'}
                             for identifier in identifiers]
        self.running = True

    def metrics(self):
        return {}

    def transfer(self, expect_existing=False):
        self.effects.append(('transfer', expect_existing))
        if self.fail_transfer:
            raise RuntimeError('Interrupted transfer')
        return {'state': 'running', 'observedImages': {n: v['reference'] for n, v in contract.images(self.request).items()},
                'guestOperationSeconds': 12, 'memoryAvailableKiB': 12345}

    def power(self):
        return 'PowerState/running' if self.running else 'PowerState/deallocated'

    def run_guest(self, action):
        self.effects.append(action)
        return {'state': 'running' if action == 'status' else 'destroyed', 'observedImages': {}}

    def az(self, *args, **kwargs):
        assert args[:2] == ('vm', 'deallocate')
        self.effects.append('deallocate')
        self.running = False

    def reset(self, record):
        self.effects.append('reset')
        self.items = [r for r in self.items if r['id'] not in azure.resource_ids(self.request).values()]
        self.running = False


class AzureTests(unittest.TestCase):
    def setUp(self):
        self.cloud = Cloud()
        self.value = azure_request()

    def execute(self, action, value=None, now=None, **kwargs):
        return azure.execute(action, value or self.value, self.cloud.factory, now=now, route_factory=lambda *args: None, **kwargs)

    def test_explicit_redeploy_resets_before_provisioning_with_new_owner_and_expiry_under_one_lease(self):
        self.execute('deploy', now=datetime(2026, 11, 24, tzinfo=timezone.utc))
        original = copy.deepcopy(self.cloud.record)
        other = {'id': '/other/resource', 'name': 'some-other-preview', 'tags': {}}
        self.cloud.items.append(other)
        self.cloud.effects = []
        changed = azure_request(database='postgresql')
        changed['target']['imageVersion'] = '24.04.202611170'
        changed['sourceSha'] = changed['deliveries']['server']['sourceSha'] = 'b' * 40
        reset = self.cloud.reset
        def under_lease(record):
            self.assertTrue(self.cloud.leased)
            self.assertEqual(original['request'], record['request'])
            reset(record)
        with patch.object(self.cloud, 'reset', side_effect=under_lease):
            value = self.execute('deploy', changed, now=datetime(2026, 11, 25, tzinfo=timezone.utc), reset_before_deploy=True)
        self.assertEqual('running', value['state'])
        self.assertEqual(['reset', 'provision', ('transfer', False)], self.cloud.effects)
        self.assertNotEqual(original['ownerId'], self.cloud.record['ownerId'])
        self.assertNotEqual(original['expiresAt'], self.cloud.record['expiresAt'])
        self.assertEqual(changed, self.cloud.record['request'])
        self.assertIn(other, self.cloud.items)
        self.assertFalse(self.cloud.leased)

    def test_redeploy_on_absent_preview_is_a_fresh_deployment(self):
        self.assertEqual('running', self.execute('deploy', reset_before_deploy=True)['state'])
        self.assertNotIn('reset', self.cloud.effects)

    def test_reset_failure_or_remaining_resources_never_starts_replacement(self):
        for failure in ('exception', 'remaining'):
            with self.subTest(failure=failure):
                self.cloud = Cloud()
                self.execute('deploy')
                original = copy.deepcopy(self.cloud.record)
                self.cloud.effects = []
                with patch.object(self.cloud, 'reset', side_effect=RuntimeError('reset failed') if failure == 'exception' else None):
                    with self.assertRaises((ValueError, RuntimeError)):
                        self.execute('deploy', reset_before_deploy=True)
                pending = copy.deepcopy(self.cloud.record)
                self.assertIsNone(pending.pop('deletion')['completedAt'])
                self.assertEqual(original, pending)
                self.assertNotIn('provision', self.cloud.effects)
                self.assertFalse(self.cloud.leased)

    def test_redeploy_preflight_and_ownership_failures_leave_existing_preview_untouched(self):
        self.execute('deploy')
        before = copy.deepcopy(self.cloud.record)
        self.cloud.effects = []
        for settings in ('not-json', '{"foundry":{"Aep:Enrollment":"override"}}'):
            with self.subTest(settings=settings), self.assertRaises(ValueError):
                self.execute('deploy', reset_before_deploy=True, extension_configuration=settings)
        self.cloud.items[0]['tags'][azure.OWNER] = 'foreign'
        with self.assertRaises(ValueError):
            self.execute('deploy', reset_before_deploy=True)
        self.assertEqual(before, self.cloud.record)
        self.assertEqual([], self.cloud.effects)

    def test_redeploy_after_reset_and_failed_transfer_can_resume_without_another_reset(self):
        self.execute('deploy')
        self.cloud.fail_transfer = True
        with self.assertRaises(RuntimeError):
            self.execute('deploy', reset_before_deploy=True)
        fresh = copy.deepcopy(self.cloud.record)
        self.assertFalse(fresh['destroyed'])
        self.cloud.effects = []
        self.cloud.fail_transfer = False
        self.assertEqual('running', self.execute('deploy')['state'])
        self.assertNotIn('reset', self.cloud.effects)
        self.assertEqual(fresh['ownerId'], self.cloud.record['ownerId'])

    def test_reset_flag_is_not_accepted_for_other_operations_or_docker_hosts(self):
        for action in ('status', 'destroy', 'validate'):
            with self.subTest(action=action), self.assertRaises(ValueError):
                self.execute(action, reset_before_deploy=True)
        from test_contract import request
        with self.assertRaises(ValueError):
            lifecycle.execute('deploy', request(), Path('/tmp/unused-host-state'), reset_before_deploy=True)
        for invalid in ('true', 1, None):
            with self.subTest(flag=invalid), self.assertRaises(ValueError):
                self.execute('deploy', reset_before_deploy=invalid)
        self.assertEqual([], self.cloud.effects)

    def test_redeploy_cannot_change_recorded_ownership_scope_or_repository(self):
        self.execute('deploy')
        self.cloud.effects = []
        for field, invalid in (('subscriptionId', '00000000-0000-4000-8000-000000000002'), ('resourceGroup', 'foreign')):
            changed = copy.deepcopy(self.value)
            changed['target'][field] = invalid
            with self.subTest(field=field), self.assertRaises(ValueError):
                self.execute('deploy', changed, reset_before_deploy=True)
        changed = copy.deepcopy(self.value)
        changed['deliveries']['server']['repository'] = 'foreign/repo'
        with self.assertRaises(ValueError):
            self.execute('deploy', changed, reset_before_deploy=True)
        self.assertEqual([], self.cloud.effects)

    def test_validation_never_initializes_azure_or_private_state(self):
        with patch.object(azure, 'Azure', side_effect=AssertionError('No cloud access')):
            result = lifecycle.execute('validate', self.value, None)
        self.assertEqual('validated', result['state'])
        self.assertEqual({}, result['providerResourceIds'])

    def test_azure_never_silently_ignores_docker_host_state_or_bootstrap_flags(self):
        for state_root, bootstrap in ((Path('/tmp/private-host-state'), None), (None, {'InitialBootstrapEnabled': True})):
            with self.subTest(state_root=state_root), self.assertRaises(ValueError):
                lifecycle.execute('deploy', self.value, state_root, bootstrap)

    def test_absent_status_and_destroy_have_no_mutating_effects(self):
        self.assertEqual('absent', self.execute('status')['state'])
        self.assertEqual('destroyed', self.execute('destroy')['state'])
        self.assertIsNone(self.cloud.record)
        self.assertEqual([], self.cloud.effects)

    def test_explicit_ubuntu_profile_can_inspect_and_remove_legacy_owned_requests(self):
        self.execute('deploy')
        explicit = copy.deepcopy(self.value)
        explicit['target']['osProfile'] = contract.AZURE_OS_PROFILE
        self.assertEqual('running', self.execute('status', explicit)['state'])
        explicit['dataMode'] = 'reset'
        self.assertEqual('destroyed', self.execute('destroy', explicit)['state'])

    def test_deploy_preserve_redeploy_keeps_ownership_expiry_and_private_ingress(self):
        first = self.execute('deploy', now=datetime(2026, 11, 24, tzinfo=timezone.utc))
        record = copy.deepcopy(self.cloud.record)
        self.assertEqual('running', first['state'])
        self.assertIsNone(first['url'])
        stopped = self.execute('destroy')
        self.assertEqual('stopped', stopped['state'])
        self.assertEqual(7, len(stopped['providerResourceIds']['resources']))
        self.assertEqual('stopped', self.execute('status')['state'])
        again = self.execute('deploy', now=datetime(2026, 11, 25, tzinfo=timezone.utc))
        self.assertEqual(record['ownerId'], self.cloud.record['ownerId'])
        self.assertEqual(first['expiresAt'], again['expiresAt'])
        self.assertEqual(12345, again['metrics']['memoryAvailableKiB'])
        self.assertEqual(12, again['metrics']['guestOperationSeconds'])
        self.assertGreaterEqual(again['metrics']['provisionAndDeploySeconds'], 0)
        self.assertFalse(self.cloud.leased)
        self.assertIn(('transfer', True), self.cloud.effects)

    def test_reset_removes_only_owned_resources_and_can_change_database_afterwards(self):
        self.execute('deploy')
        other = {'id': '/other/resource', 'name': 'some-other-preview', 'tags': {}}
        self.cloud.items.append(other)
        reset = copy.deepcopy(self.value)
        reset['dataMode'] = 'reset'
        for _ in range(2):
            self.assertEqual([], self.execute('destroy', reset)['providerResourceIds']['resources'])
        self.assertEqual([other], self.cloud.items)
        self.assertTrue(self.cloud.record['destroyed'])
        self.assertEqual('running', self.execute('deploy', azure_request(database='postgresql'))['state'])

    def test_reset_allows_a_corrected_os_image_and_keeps_scope_isolation(self):
        self.execute('deploy')
        reset = copy.deepcopy(self.value)
        reset['dataMode'] = 'reset'
        self.execute('destroy', reset)
        changed = copy.deepcopy(self.value)
        changed['target']['imageVersion'] = '24.04.202611120'
        self.assertEqual('running', self.execute('deploy', changed)['state'])
        self.assertTrue(self.cloud.record['initialized'])

    def test_foreign_or_unmanaged_resources_are_never_adopted_or_deleted(self):
        for action in ('deploy', 'status', 'destroy'):
            for owner in (None, 'another-owner'):
                self.cloud.items = [{'id': azure.resource_ids(self.value)['virtualMachine'],
                                     'name': azure.prefix(self.value) + '-vm', 'tags': {azure.OWNER: owner}}]
                with self.subTest(action=action, owner=owner), self.assertRaises(ValueError):
                    self.execute(action)
        self.assertIsNone(self.cloud.record)
        self.assertEqual([], self.cloud.effects)

    def test_platform_agent_children_require_an_owned_parent_vm(self):
        self.execute('deploy')
        child = {'id': azure.resource_ids(self.value)['virtualMachine'] + '/extensions/RunCommandLinux',
                 'name': azure.prefix(self.value) + '-vm/RunCommandLinux', 'tags': {}}
        self.cloud.items.append(child)
        self.assertEqual('running', self.execute('status')['state'])
        self.cloud.items = [child]
        with self.assertRaises(ValueError):
            self.execute('destroy')

    def test_partial_transfer_is_recoverable_without_new_owner_or_expiry(self):
        self.cloud.fail_transfer = True
        with self.assertRaises(RuntimeError):
            self.execute('deploy')
        owner = self.cloud.record['ownerId']
        expiry = self.cloud.record['expiresAt']
        self.assertFalse(self.cloud.leased)
        self.cloud.fail_transfer = False
        self.assertEqual('running', self.execute('deploy')['state'])
        self.assertEqual(owner, self.cloud.record['ownerId'])
        self.assertEqual(expiry, self.cloud.record['expiresAt'])

    def test_stale_digests_database_changes_and_target_drift_are_rejected(self):
        self.execute('deploy')
        previous_effects = len(self.cloud.effects)
        changed = copy.deepcopy(self.value)
        changed['deliveries']['worker']['digest'] = 'sha256:' + 'e' * 64
        with self.assertRaises(ValueError):
            self.execute('destroy', changed)
        with self.assertRaises(ValueError):
            self.execute('deploy', azure_request(database='postgresql'))
        for key, value in (('region', 'eastus'), ('imageVersion', '24.04.202601010'), ('resourceGroup', 'other')):
            changed = copy.deepcopy(self.value)
            changed['target'][key] = value
            with self.subTest(key=key), self.assertRaises(ValueError):
                self.execute('deploy', changed)
        self.assertEqual(previous_effects, len(self.cloud.effects))

    def test_azure_contract_rejects_mutable_os_and_unsupported_sizes(self):
        for key, invalid in (('imageVersion', 'latest'), ('imageVersion', '24.04'), ('resourceGroup', '../group'), ('vmSize', 'Standard_D64s_v5')):
            value = copy.deepcopy(self.value)
            value['target'][key] = invalid
            with self.subTest(key=key), self.assertRaises(ValueError):
                contract.validate(value)

    def test_lease_contention_stops_before_infrastructure_mutation(self):
        self.execute('deploy')
        count = len(self.cloud.effects)
        self.cloud.leased = True
        with self.assertRaises(ValueError):
            self.execute('destroy')
        self.assertEqual(count, len(self.cloud.effects))

    def test_observed_vm_must_have_no_managed_identity_and_match_selected_infrastructure(self):
        instance = {'location': 'westeurope', 'hardwareProfile': {'vmSize': 'Standard_B2ms'},
                    'storageProfile': {'imageReference': {'version': self.value['target']['imageVersion']}}}
        azure.verify_vm(self.value, instance)
        for path, value in ((('identity',), {'type': 'SystemAssigned'}), (('identity',), {'type': 'UserAssigned'}),
                            (('hardwareProfile', 'vmSize'), 'Standard_B4ms'), (('location',), 'eastus'),
                            (('storageProfile', 'imageReference', 'version'), 'latest')):
            changed = copy.deepcopy(instance)
            selected = changed
            for key in path[:-1]:
                selected = selected[key]
            selected[path[-1]] = value
            with self.subTest(path=path, value=value), self.assertRaises(ValueError):
                azure.verify_vm(self.value, changed)

    def test_guest_request_uses_same_digests_without_cloud_credentials(self):
        with patch.object(lifecycle, 'docker', return_value='actual-daemon'):
            guest = azure_host.local_request(self.value)
        self.assertEqual('docker', guest['provider'])
        self.assertEqual('actual-daemon', guest['target']['daemonId'])
        for name in ('server', 'worker'):
            self.assertEqual(contract.images(self.value)[name]['reference'].split('@')[1], contract.images(guest)[name]['reference'].split('@')[1])
            self.assertTrue(contract.images(guest)[name]['reference'].startswith('localhost:5001/'))
        self.assertNotIn('subscriptionId', json.dumps(guest))

    def test_guest_forwards_observed_bootstrap_receipt_without_claiming_requested_profiles(self):
        guids = ['00000000-0000-4000-8000-000000000001', '00000000-0000-4000-8000-000000000002']
        value = azure_request(deployment_profiles=[{'guid': guid, 'settingsSha256': 'a' * 64,
            'contentSha256': 'b' * 64} for guid in guids])
        for state, applied, outcome in (('running', guids, 'ready'), ('drifted', guids[:1], 'not-confirmed')):
            with self.subTest(state=state), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                (root / 'azure-request.json').write_text(json.dumps(value))
                observed = {'state': state, 'observedImages': {}, 'expiresAt': None,
                    'deploymentProfiles': applied, 'bootstrapOutcome': outcome,
                    'privateConfiguration': 'must-not-be-exported'}
                with patch.object(lifecycle, 'docker', return_value='actual-daemon'), \
                        patch.object(lifecycle, 'execute', return_value=observed):
                    result = azure_host.run('status', value, root=root)
                self.assertEqual(applied, result['deploymentProfiles'])
                self.assertEqual(outcome, result['bootstrapOutcome'])
                self.assertEqual(state, result['state'])
                self.assertNotIn('must-not-be-exported', json.dumps(result))

    def test_run_command_uses_only_protected_url_and_deletes_it_afterwards(self):
        self.execute('deploy')
        with tempfile.TemporaryDirectory() as temporary:
            client = object.__new__(azure.Azure)
            client.request, client.directory = self.value, Path(temporary)
            calls = []
            secret = 'https://private.example.test/image?sig=disposable-test-value'
            def invoke(*args, **kwargs):
                calls.append(args)
                if args[0:3] == ('rest', '--method', 'put'):
                    body = json.loads((client.directory / 'run-command.json').read_text())
                    self.assertEqual(0o600, (client.directory / 'run-command.json').stat().st_mode & 0o777)
                    self.assertNotIn(secret, body['properties']['source']['script'])
                    self.assertEqual([], body['properties']['parameters'])
                    self.assertEqual(secret, body['properties']['protectedParameters'][0]['value'])
                if args[0:3] == ('rest', '--method', 'get'):
                    return {'properties': {'instanceView': {'executionState': 'Succeeded', 'exitCode': 0,
                            'output': 'AGENTSTRATION_RESULT={"state":"running","observedImages":{}}'}}}
            client.az = invoke
            client.read = self.cloud.read
            result = client.run_guest('deploy', url=secret, checksum='a' * 64)
            self.assertEqual('running', result['state'])
            self.assertFalse((client.directory / 'run-command.json').exists())
            self.assertEqual(('rest', '--method', 'delete'), calls[-1][:3])

    def test_staged_blob_is_removed_when_the_guest_command_fails(self):
        with tempfile.TemporaryDirectory() as temporary:
            client = object.__new__(azure.Azure)
            client.request, client.directory = self.value, Path(temporary)
            blobs = set()
            def storage(*args, **kwargs):
                name = args[args.index('--name') + 1]
                if args[:2] == ('blob', 'upload'):
                    blobs.add(name)
                if args[:2] == ('blob', 'generate-sas'):
                    self.assertEqual('r', args[args.index('--permissions') + 1])
                    self.assertIn('--https-only', args)
                    self.assertIn('--as-user', args)
                    return 'https://private.example.test/read-only-fixture'
                if args[:2] == ('blob', 'delete'):
                    blobs.remove(name)
            client.storage = storage
            client.run_guest = lambda *args, **kwargs: (_ for _ in ()).throw(RuntimeError('Guest interrupted'))
            with patch.object(azure, 'bundle_images', return_value=(Path(temporary) / 'bundle.tar.gz', 'a' * 64)):
                with self.assertRaises(RuntimeError):
                    client.transfer()
            self.assertEqual(set(), blobs)

    def test_status_combines_legacy_guest_result_with_current_health_probe(self):
        self.execute('deploy')
        snapshot = {'server': {'state': 'running', 'health': 'healthy', 'restarts': 0}}
        with tempfile.TemporaryDirectory() as temporary:
            client = object.__new__(azure.Azure)
            client.request, client.directory = self.value, Path(temporary)
            client.read = self.cloud.read
            def invoke(*args, **kwargs):
                if args[:3] == ('rest', '--method', 'get'):
                    output = 'AGENTSTRATION_RESULT={"state":"running","observedImages":{}}\nAGENTSTRATION_HEALTH=' + json.dumps(snapshot)
                    return {'properties': {'instanceView': {'executionState': 'Succeeded', 'exitCode': 0, 'output': output}}}
            client.az = invoke
            self.assertEqual(snapshot, client.run_guest('status')['health'])
            self.assertFalse((client.directory / 'run-command.json').exists())

    def test_provider_command_failure_never_echoes_credentials_or_raw_logs(self):
        secret = 'public-disposable-secret-fixture'
        with patch.object(subprocess, 'run', return_value=subprocess.CompletedProcess([], 1, secret, secret)):
            with self.assertRaises(RuntimeError) as error:
                azure.command(['az', 'rest', '--body', secret])
        self.assertNotIn(secret, str(error.exception))

    def test_provider_error_identifies_the_storage_operation_without_echoing_parameters(self):
        secret = 'https://private.example.test/bundle?sig=disposable-fixture'
        failure = subprocess.CompletedProcess([], 1, secret, 'ERROR: (AuthorizationPermissionMismatch) ' + secret)
        with patch.object(subprocess, 'run', return_value=failure):
            with self.assertRaises(RuntimeError) as error:
                azure.command(['az', 'storage', 'container', 'show', '--name', 'previews', '--connection-string', secret])
        self.assertIn('az storage container show', str(error.exception))
        self.assertIn('[AuthorizationPermissionMismatch]', str(error.exception))
        self.assertNotIn(secret, str(error.exception))
        self.assertNotIn('--connection-string', str(error.exception))

    def test_arm_json_errors_report_nested_codes_without_messages_or_targets(self):
        secret = 'https://private.example.test/bundle?sig=disposable-fixture'
        payload = {'error': {'code': 'InvalidTemplateDeployment', 'message': secret,
                             'details': [{'code': 'InvalidParameter', 'target': secret, 'message': secret},
                                         {'code': 'InvalidTemplateDeployment', 'message': secret}]}}
        failure = subprocess.CompletedProcess([], 1, secret, 'ERROR: ' + json.dumps(payload))
        with patch.object(subprocess, 'run', return_value=failure):
            with self.assertRaises(RuntimeError) as error:
                azure.command(['az', 'deployment', 'group', 'create', '--parameters', secret])
        self.assertIn('az deployment group create', str(error.exception))
        self.assertIn('[InvalidTemplateDeployment, InvalidParameter]', str(error.exception))
        self.assertNotIn(secret, str(error.exception))

    def test_error_codes_ignore_message_contents_invalid_values_and_malformed_json(self):
        for code in ('secret/value', 'x' * 81, ['AuthorizationFailed'], None):
            with self.subTest(code=code):
                payload = {'code': code, 'message': '{"code":"SensitiveMessageContent"}',
                           'target': {'code': 'SensitiveTargetContent'}, 'details': 'not a detail list'}
                self.assertEqual([], azure.error_codes('ERROR: ' + json.dumps(payload)))
        self.assertEqual([], azure.error_codes('ERROR: {not-json; disposable fixture'))
        self.assertEqual([], azure.error_codes('WARNING: {"code":"SensitiveWarningContent"}\nERROR: plain failure'))
        self.assertEqual([], azure.error_codes('ERROR: plain message containing {"code":"SensitiveMessageContent"}'))
        self.assertEqual(['AuthorizationFailed'], azure.error_codes('ERROR: (AuthorizationFailed) {not-json'))

    def test_rest_errors_retain_only_codes_from_a_complete_known_http_wrapper(self):
        secret = 'https://private.example.test/fixture?sig=disposable-fixture'
        for reason, code in (('Not Found', 'SecretNotFound'), ('Forbidden', 'AuthorizationFailed'),
                             ('Bad Request', 'BadParameter'), ('Conflict', 'Conflict')):
            with self.subTest(reason=reason):
                payload = {'error': {'code': code, 'message': secret, 'target': secret,
                                    'details': [{'code': 'NestedFailure', 'message': secret}]}}
                failure = subprocess.CompletedProcess([], 1, secret, 'ERROR: ' + reason + '(' + json.dumps(payload) + ')')
                with patch.object(subprocess, 'run', return_value=failure):
                    with self.assertRaises(RuntimeError) as error:
                        azure.command(['az', 'rest', '--method', 'get', '--url', secret])
                self.assertIn('[' + code + ', NestedFailure]', str(error.exception))
                self.assertNotIn(secret, str(error.exception))

        for diagnostic in ('Not Found({not-json})', 'Not Found({"code":"SecretNotFound"}',
                           'Not Found({"code":"SecretNotFound"} arbitrary message)',
                           'plain message({"code":"SensitiveMessageContent"})',
                           'WARNING: Not Found({"code":"SensitiveWarningContent"})\nERROR: plain failure'):
            with self.subTest(diagnostic=diagnostic):
                self.assertEqual([], azure.error_codes('ERROR: ' + diagnostic))

    def test_error_code_output_is_bounded_for_large_arm_detail_lists(self):
        payload = {'code': 'InvalidTemplateDeployment',
                   'details': [{'code': 'Failure' + str(i)} for i in range(100)]}
        codes = azure.error_codes('ERROR: ' + json.dumps(payload))
        self.assertLessEqual(len(codes), 6)
        self.assertIn('InvalidTemplateDeployment', codes)

    @unittest.skipUnless(shutil.which('az'), 'Azure CLI is needed for the offline command-line boundary check.')
    def test_storage_arguments_match_the_installed_azure_cli_without_authentication(self):
        client = object.__new__(azure.Azure)
        client.account, client.container = 'accountfixture', 'previews'
        calls = []
        client.az = lambda *args, **kwargs: calls.append(args)
        operations = [('container', 'show'), ('blob', 'exists', '--name', 'owner.json'),
                      ('blob', 'lease', 'acquire', '--blob-name', 'owner.json', '--lease-duration', '-1'),
                      ('blob', 'lease', 'release', '--blob-name', 'owner.json', '--lease-id', 'disposable-fixture'),
                      ('blob', 'generate-sas', '--name', 'bundle.tar.gz', '--permissions', 'r', '--https-only', '--as-user', '--full-uri')]
        with tempfile.TemporaryDirectory() as temporary:
            environment = {**os.environ, 'AZURE_CONFIG_DIR': temporary, 'AZURE_CORE_COLLECT_TELEMETRY': 'false',
                           'AZURE_EXTENSION_USE_DYNAMIC_INSTALL': 'no', 'NO_COLOR': '1'}
            for operation in operations:
                client.storage(*operation)
                command_name = list(operation[:next((i for i, arg in enumerate(operation) if arg.startswith('--')), len(operation))])
                help_text = subprocess.run(['az', 'storage', *command_name, '--help'], env=environment,
                                           text=True, capture_output=True, check=True, timeout=60).stdout
                supported = set(re.findall(r'(?m)^\s+(--[a-z][a-z0-9-]*)\b', help_text))
                for argument in calls[-1]:
                    if argument.startswith('--'):
                        with self.subTest(operation=command_name, argument=argument):
                            self.assertIn(argument, supported)

    def test_guest_wrapper_is_valid_shell_and_never_embeds_a_download_credential(self):
        for action in ('deploy', 'status', 'destroy'):
            script = azure.guest_script(action, self.value, 'a' * 64 if action == 'deploy' else None)
            subprocess.run(['bash', '-n'], input=script, text=True, check=True)
            self.assertNotIn('GHCR', script)
            self.assertNotIn('sig=', script)
        with self.assertRaises(ValueError):
            azure.guest_script('deploy', self.value, 'injected;command')


if __name__ == '__main__':
    unittest.main()
