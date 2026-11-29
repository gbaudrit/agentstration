"""Protected administration is observable without claiming deployment readiness."""
import json
import os
from pathlib import Path
import tempfile
import unittest
import sys
from unittest.mock import patch

import access
import access_host
import azure
import azure_host
import cloudflare
import contract
import lifecycle
import preview
import preview_feedback
from test_access import Cloud as Cloudflare, environment
from test_azure import Cloud, azure_request
from test_lifecycle import Host

GUID = '2e65e8a4-0f73-49b6-ae24-636a65d7e793'


def failed_guest(value, owner='00000000-0000-4000-8000-000000000020', credential_context=None):
    """Run the real guest and Docker lifecycle against the existing bounded Docker fake."""
    host = Host()
    events = []
    def docker(*args):
        if args[:2] == ('ps', '--all'):
            return ''
        if args[0] == 'run':
            return 'registry'
        if args == ('inspect', azure_host.REGISTRY_NAME):
            return json.dumps([{'Id': 'registry', 'Config': {'Labels': {'io.agentstration.preview.transfer': value['environmentId']}}}])
        if args == ('rm', '--force', 'registry'):
            return 'registry'
        return host.docker(*args)
    def open_connector(*_args, **_kwargs):
        events.append('administration-connected')
        host.fail_up = True
        next(item for item in host.resources['containers']
             if item['Config']['Labels']['com.docker.compose.service'] == 'server')['State']['Health']['Status'] = 'unhealthy'
    def compose(directory, *args, **kwargs):
        events.append(tuple(args))
        return host.compose(directory, *args, **kwargs)
    with tempfile.TemporaryDirectory() as temporary, patch.dict(os.environ, {}, clear=False), \
            patch.object(lifecycle, 'docker', side_effect=docker), patch.object(lifecycle, 'inventory', side_effect=host.inventory), \
            patch.object(preview, 'compose', side_effect=compose), patch.object(preview, 'verify') as verify, \
            patch.object(azure_host.subprocess, 'run'), patch.object(access_host, 'stop'), \
            patch.object(access_host, 'wait_for_administration'), patch.object(access_host, 'start', side_effect=open_connector), \
            patch.object(access_host, 'ready', return_value=True), patch.object(access_host, 'administration_ready', return_value=True), \
            patch.object(access_host, 'application_ready', return_value=False):
        root = Path(temporary)
        result = azure_host.run('deploy', value,
            registry_image=preview.read_json(azure.TRANSPORT)['registryImage'], root=root, access_owner=owner, credential_context=credential_context,
            access_config={'ownerId': owner, 'hostname': 'dev-' + value['environmentId'] + '.agentstration.cloud',
                           'token': 'private-connector-fixture'})
        metadata = preview.read_json(root / 'state' / value['environmentId'] / 'lifecycle.json')
        verify.assert_not_called()
        return result, metadata, events


class AdministrationTests(unittest.TestCase):
    def request(self):
        return {**azure_request(deployment_profiles=[{'guid': GUID, 'settingsSha256': 'a' * 64,
            'contentSha256': 'b' * 64}]), 'environmentId': 'pr-17'}

    def test_guest_opens_after_start_but_before_full_readiness_and_never_acknowledges_failed_profiles(self):
        result, metadata, events = failed_guest(self.request())
        self.assertEqual('unhealthy', result['state'])
        self.assertTrue(result['administrationReady'])
        self.assertFalse(result['applicationReady'])
        self.assertTrue(result['accessReady'])
        self.assertEqual([], result['deploymentProfiles'])
        self.assertEqual('not-confirmed', result['bootstrapOutcome'])
        self.assertNotIn('appliedDeploymentProfiles', metadata)
        self.assertLess(events.index(('up', '--detach')), events.index('administration-connected'))
        self.assertLess(events.index('administration-connected'), events.index(('up', '--detach', '--wait', '--wait-timeout', '180')))
        self.assertNotIn('private-connector-fixture', json.dumps(result))

    def test_provider_retains_verified_administration_from_the_real_failed_guest_receipt(self):
        cloud, api = Cloud(), Cloudflare()
        value = self.request()
        cloud.closed_ingress = lambda: cloud.effects.append('closed-ingress')
        def routes(request, record, save, _env):
            return access.Routes(request, record, save, environment(), api)
        def transfer(expect_existing=False, connector=None):
            self.assertIsNotNone(connector)
            return failed_guest(value, cloud.record['ownerId'])[0]
        cloud.transfer = transfer
        with patch.object(access, 'probe') as probe:
            result = azure.execute('deploy', value, cloud.factory, route_factory=routes, guard=lambda _record: True)
            self.assertEqual('unhealthy', result['state'])
            self.assertTrue(result['administrationReady'])
            self.assertFalse(cloud.record['initialized'])
            self.assertTrue(cloud.record['access']['verified'])
            self.assertEqual('https://dev-pr-17.agentstration.cloud', result['url'])
            self.assertEqual(1, len(api.dns))
            self.assertTrue(probe.call_args.kwargs['administration'])
            cloud.run_guest = lambda action: failed_guest(value, cloud.record['ownerId'])[0]
            status = azure.execute('status', value, cloud.factory, route_factory=routes)
            self.assertEqual(result['url'], status['url'])
            api.policies[0]['decision'] = 'bypass'
            with self.assertRaises(ValueError):
                azure.execute('status', value, cloud.factory, route_factory=routes)
            self.assertEqual([], api.dns)

    def test_another_server_digest_cannot_authorize_administrative_publication(self):
        value = self.request()
        guest = {'administrationReady': True, 'accessReady': True,
                 'observedImages': {'server': 'localhost/server@sha256:' + 'f' * 64}}
        self.assertFalse(azure.administration_available(value, guest))
        guest['observedImages']['server'] = contract.images(value)['server']['reference']
        self.assertTrue(azure.administration_available(value, guest))
        guest['administrationReady'] = 'true'
        self.assertFalse(azure.administration_available(value, guest))

    def test_administrative_probe_requires_access_denial_and_the_exact_empty_startup_signal(self):
        for final in (200, 204, 503):
            with self.subTest(final=final), patch.object(access, 'response', side_effect=[
                    (403, '', False), (403, '', False), (final, '', False)]) as response:
                if final == 204:
                    access.probe('https://dev-pr-17.agentstration.cloud', cloudflare.configuration(environment()), administration=True, attempts=1)
                else:
                    with self.assertRaises(ValueError):
                        access.probe('https://dev-pr-17.agentstration.cloud', cloudflare.configuration(environment()), administration=True, attempts=1)
                self.assertTrue(all(call.args[2] == '/startup/ready' for call in response.call_args_list))
        with patch.object(access, 'response', return_value=(204, '', False)), self.assertRaises(ValueError):
            access.probe('https://dev-pr-17.agentstration.cloud', cloudflare.configuration(environment()), administration=True, attempts=1)

    def test_feedback_distinguishes_administration_from_successful_initialization(self):
        value = self.request()
        result = azure.azure_result(value, 'unhealthy', [], guest={
            'administrationReady': True, 'applicationReady': False})
        result['url'] = 'https://dev-pr-17.agentstration.cloud'
        text = preview_feedback.completed(result, 'deploy', 'owner/repo', '', value)
        self.assertIn('Administration available', text)
        self.assertIn('ordinary execution remains fenced', text)
        self.assertIn('none confirmed', text)
        self.assertNotIn('Preview ready', text)

    def test_guest_signal_never_follows_a_redirect(self):
        handler = access_host.NoSignalRedirect()
        self.assertIsNone(handler.redirect_request(None, None, None, None, None))

    def test_cli_writes_the_public_unready_result_before_failing_deployment(self):
        value = self.request()
        result = azure.azure_result(value, 'unhealthy', [], guest={'administrationReady': True})
        result['url'] = 'https://dev-pr-17.agentstration.cloud'
        with tempfile.TemporaryDirectory() as temporary:
            request_path, output = Path(temporary) / 'request.json', Path(temporary) / 'result.json'
            request_path.write_text(json.dumps(value))
            with patch.object(sys, 'argv', ['lifecycle.py', 'deploy', '--request', str(request_path), '--output', str(output)]), \
                    patch.object(lifecycle, 'execute', return_value=result), self.assertRaisesRegex(RuntimeError, 'readiness'):
                lifecycle.main()
            self.assertEqual(result, json.loads(output.read_text()))

