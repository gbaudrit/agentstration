"""Offline private SMTP delivery, provider isolation and public feedback boundaries."""
import copy
import json
import os
from pathlib import Path
import smtplib
import ssl
import unittest
from unittest.mock import MagicMock, patch

import azure
import azure_credentials
import lifecycle
import preview_feedback
import preview_mail
import reconcile
import workflow_result
from test_azure import azure_request
from test_azure_credentials import OWNER
from test_manual import Metadata, VARIABLES
from test_reconcile import API, NOW
import manual


SETTINGS = {
    'PREVIEW_EMAIL_ENABLED': 'true', 'PREVIEW_SMTP_HOST': 'smtp.example.test',
    'PREVIEW_SMTP_PORT': '465', 'PREVIEW_SMTP_TLS': 'ssl', 'PREVIEW_SMTP_FROM': 'notifications@example.test',
    'PREVIEW_SMTP_USERNAME': 'private-mail-user', 'PREVIEW_SMTP_PASSWORD': 'private-mail-password',
    'PREVIEW_EMAIL_RECIPIENTS': 'reader@example.test,other@example.test'
}


def fixture():
    request = {**azure_request(), 'environmentId': 'pr-1'}
    record = {'ownerId': OWNER, 'expiresAt': '2026-11-29T12:00:00+00:00', 'credential': {
        'vaultName': 'preview-vault', 'vaultId': azure_credentials.vault_id(request, 'preview-vault'),
        'secretName': 'pv-pr-1-' + OWNER.replace('-', '') + '-admin-password', 'principalId': None}}
    result = azure.azure_result(request, 'running', [], record, {'credentialPublished': True})
    result['url'] = 'https://dev-pr-1.example.test'
    return request, result


class MailTests(unittest.TestCase):
    def test_verified_implicit_tls_only_emails_reference_and_keeps_recipients_private(self):
        request, original = fixture()
        client = MagicMock()
        client.send_message.return_value = {}
        with patch.object(smtplib, 'SMTP_SSL') as connect, patch.object(smtplib, 'SMTP') as plain:
            connect.return_value.__enter__.return_value = client
            result = preview_mail.finish(original, request, 'deploy', SETTINGS)
        self.assertEqual('email-submitted', result['bootstrapCredentialDelivery'])
        self.assertNotIn('bootstrapCredential', result)
        self.assertIn('bootstrapCredential', original)
        plain.assert_not_called()
        options = connect.call_args.kwargs
        self.assertEqual(('smtp.example.test', 465, 20), (options['host'], options['port'], options['timeout']))
        self.assertTrue(options['context'].check_hostname)
        self.assertEqual(ssl.CERT_REQUIRED, options['context'].verify_mode)
        client.login.assert_called_once_with('private-mail-user', 'private-mail-password')
        message = client.send_message.call_args.args[0]
        body = message.get_content()
        self.assertIn(original['bootstrapCredential']['secretName'], body)
        self.assertIn(original['bootstrapCredential']['portalUrl'], body)
        self.assertIn(original['url'], body)
        self.assertNotIn('private-mail-password', message.as_string())
        self.assertNotIn('reader@example.test', message.as_string())
        self.assertEqual(['reader@example.test', 'other@example.test'], client.send_message.call_args.kwargs['to_addrs'])
        text = json.dumps(result) + preview_feedback.completed(result, 'deploy', 'owner/repo', '', request) + workflow_result.render(result)
        for value in (*original['bootstrapCredential'].values(), SETTINGS['PREVIEW_SMTP_PASSWORD'], 'reader@example.test'):
            self.assertNotIn(value, text)

    def test_starttls_precedes_authentication_and_never_falls_back_to_plaintext(self):
        request, result = fixture()
        client = MagicMock()
        client.send_message.return_value = {}
        with patch.object(smtplib, 'SMTP') as connect:
            connect.return_value.__enter__.return_value = client
            value = preview_mail.finish(result, request, 'deploy', {**SETTINGS, 'PREVIEW_SMTP_PORT': '587', 'PREVIEW_SMTP_TLS': 'starttls'})
        self.assertEqual('email-submitted', value['bootstrapCredentialDelivery'])
        names = [call[0] for call in client.method_calls]
        self.assertEqual(['ehlo', 'starttls', 'ehlo', 'login', 'send_message'], names)
        self.assertTrue(client.starttls.call_args.kwargs['context'].check_hostname)
        for failure in (smtplib.SMTPNotSupportedError('private provider response'), ssl.SSLCertVerificationError('private certificate response')):
            client.reset_mock()
            client.starttls.side_effect = failure
            with patch.object(smtplib, 'SMTP') as connect:
                connect.return_value.__enter__.return_value = client
                value = preview_mail.finish(result, request, 'deploy', {**SETTINGS, 'PREVIEW_SMTP_TLS': 'starttls'})
            self.assertEqual('email-failed', value['bootstrapCredentialDelivery'])
            client.login.assert_not_called()

    def test_invalid_protected_configuration_and_smtp_failures_never_republish_reference(self):
        request, result = fixture()
        for key, invalid in (('PREVIEW_EMAIL_ENABLED', 'typo'), ('PREVIEW_SMTP_HOST', 'https://mail.invalid'),
                             ('PREVIEW_SMTP_PORT', '0'), ('PREVIEW_SMTP_TLS', 'plain'), ('PREVIEW_SMTP_FROM', 'a@example.test\r\nBcc: x@example.test'),
                             ('PREVIEW_EMAIL_RECIPIENTS', 'reader@example.test\nattacker@example.test'),
                             ('PREVIEW_EMAIL_RECIPIENTS', ','.join(['reader@example.test'] * 11)), ('PREVIEW_SMTP_PASSWORD', '')):
            with self.subTest(key=key), patch.object(smtplib, 'SMTP_SSL') as smtp:
                value = preview_mail.finish(result, request, 'deploy', {**SETTINGS, key: invalid})
                self.assertEqual('email-failed', value['bootstrapCredentialDelivery'])
                self.assertEqual('running', value['state'])
                self.assertNotIn('bootstrapCredential', value)
                smtp.assert_not_called()
        for failure in (OSError('private provider response'), smtplib.SMTPAuthenticationError(535, b'private authentication response')):
            with patch.object(smtplib, 'SMTP_SSL', side_effect=failure):
                value = preview_mail.finish(result, request, 'deploy', SETTINGS)
            text = json.dumps(value) + preview_feedback.completed(value, 'deploy', 'owner/repo', '', request)
            self.assertIn('Email notification failed', text)
            self.assertNotIn('private', text)
            self.assertNotIn('preview-vault', text)

    def test_status_destroy_unconfirmed_or_forged_access_does_not_send(self):
        request, result = fixture()
        with patch.object(preview_mail, 'send') as send:
            for operation in ('status', 'destroy'):
                value = preview_mail.finish(result, request, operation, SETTINGS)
                self.assertEqual('email', value['bootstrapCredentialDelivery'])
            for change in ({'url': None}, {'url': 'https://attacker.invalid'}, {'bootstrapCredentialPublished': False},
                           {'environmentId': 'pr-2'}, {'sourceSha': 'f' * 40}, {'state': 'stopped'},
                           {'bootstrapCredential': {**result['bootstrapCredential'], 'portalUrl': 'https://attacker.invalid'}}):
                value = preview_mail.finish({**result, **change}, request, 'deploy', SETTINGS)
                self.assertNotIn('bootstrapCredential', value)
            unpublished = {key: val for key, val in result.items() if key != 'bootstrapCredential'}
            self.assertEqual(unpublished, preview_mail.finish(unpublished, request, 'deploy', SETTINGS))
            send.assert_not_called()

    def test_partial_recipient_refusal_retains_the_preview_without_a_public_link_fallback(self):
        request, result = fixture()
        client = MagicMock()
        client.send_message.return_value = {'other@example.test': (550, b'private provider response')}
        with patch.object(smtplib, 'SMTP_SSL') as connect:
            connect.return_value.__enter__.return_value = client
            value = preview_mail.finish(result, request, 'deploy', SETTINGS)
        self.assertEqual('running', value['state'])
        self.assertEqual(result['url'], value['url'])
        self.assertEqual('email-failed', value['bootstrapCredentialDelivery'])
        text = json.dumps(value) + preview_feedback.completed(value, 'deploy', 'owner/repo', '', request)
        self.assertNotIn('private provider response', text)
        self.assertNotIn('other@example.test', text)
        self.assertNotIn('preview-vault', text)

    def test_partial_administration_can_notify_without_claiming_deployment_readiness(self):
        request, result = fixture()
        result.update(state='unhealthy', administrationReady=True, applicationReady=False)
        with patch.object(preview_mail, 'send') as send:
            value = preview_mail.finish(result, request, 'deploy', SETTINGS)
        self.assertEqual('unhealthy', value['state'])
        self.assertEqual('email-submitted', value['bootstrapCredentialDelivery'])
        self.assertIn('initialization incomplete', preview_feedback.completed(value, 'deploy', 'owner/repo', '', request))
        send.assert_called_once()

    def test_manual_provider_boundary_isolates_settings_restores_them_and_preserves_disabled_behavior(self):
        request, result = fixture()
        def execute(*args, **kwargs):
            self.assertTrue(all(key not in os.environ for key in preview_mail.SETTINGS))
            return copy.deepcopy(result)
        with patch.dict(os.environ, SETTINGS), patch.object(azure, '_execute', side_effect=execute), patch.object(preview_mail, 'send') as send:
            value = lifecycle.execute('deploy', request, None)
            self.assertEqual('email-submitted', value['bootstrapCredentialDelivery'])
            self.assertEqual(SETTINGS['PREVIEW_SMTP_PASSWORD'], os.environ['PREVIEW_SMTP_PASSWORD'])
            azure.execute('status', request)
            self.assertEqual(1, send.call_count)
        for settings in ({}, {**SETTINGS, 'PREVIEW_EMAIL_ENABLED': 'false'}):
            self.assertIs(result, preview_mail.finish(result, request, 'deploy', settings))
        with patch.dict(os.environ, SETTINGS), patch.object(azure, '_execute', side_effect=ValueError('fixture')):
            with self.assertRaises(ValueError):
                azure.execute('deploy', request)
            self.assertEqual(SETTINGS['PREVIEW_SMTP_PASSWORD'], os.environ['PREVIEW_SMTP_PASSWORD'])

    def test_automatic_deployment_uses_same_mail_boundary_without_recipients_from_pr(self):
        api = API()
        github = reconcile.GitHub('owner/repo', api)
        request, value = fixture()
        def owned(operation, selected, *args):
            self.assertTrue(all(key not in os.environ for key in preview_mail.SETTINGS))
            return {**value, 'sourceSha': selected['sourceSha'], 'images': azure.contract.images(selected)}
        with patch.dict(os.environ, SETTINGS), patch.object(azure, '_execute', side_effect=owned), patch.object(preview_mail, 'send') as send:
            report = reconcile.reconcile(github, [], [], VARIABLES, apply=True,
                selector=manual.PublishedImages('owner/repo', Metadata().run), now=NOW)
        self.assertEqual([], report['failures'])
        send.assert_called_once()
        self.assertEqual(SETTINGS['PREVIEW_EMAIL_RECIPIENTS'], send.call_args.args[0]['PREVIEW_EMAIL_RECIPIENTS'])
        self.assertNotIn('preview-vault', json.dumps(api.comments))
        self.assertNotIn('bootstrapCredential', json.dumps(report))

    def test_both_trusted_workflow_paths_wire_credentials_from_protected_secrets(self):
        for filename in ('preview-environment.yml', 'preview-reconcile.yml'):
            text = (Path(__file__).resolve().parents[2] / '.github/workflows' / filename).read_text()
            for name in ('PREVIEW_SMTP_USERNAME', 'PREVIEW_SMTP_PASSWORD', 'PREVIEW_EMAIL_RECIPIENTS'):
                self.assertIn(name + ': ${{ secrets.' + name + ' }}', text)
            self.assertIn('PREVIEW_EMAIL_ENABLED: ${{ vars.PREVIEW_EMAIL_ENABLED }}', text)
