"""Cross-feature qualification fixtures. No provider, registry or GitHub connection."""
import json
from pathlib import Path
import unittest
from unittest.mock import patch

import azure
import contract
import deployment_profiles as profiles
import manual
import preview
import profile_example
from test_administration_access import failed_guest
from test_deployment_profiles import GUID, Source, body
from test_extensions import receipt
from test_issue_commands import GitHub
from test_manual import VARIABLES, options


class QualificationFixtures(unittest.TestCase):
    def setUp(self):
        # Stage the opt-in file only in the synthetic PR tree. Keep it out of shipped images.
        self.source = Source()
        path = profiles.settings_path(profile_example.WAIT_GUID)
        self.source.files[path] = (Path(__file__).parent / 'fixtures' / Path(path).name).read_text()
        shared = preview.ROOT / 'deploy/bootstrap/profiles/openapi-configuration'
        for file in shared.glob('*.yaml'):
            self.source.files[file.relative_to(preview.ROOT).as_posix()] = file.read_text()
        self.source.body = body([GUID, profile_example.WAIT_GUID])
        self.selector = manual.PublishedImages('owner/repo', self.source.run)

    def resolve(self, selection):
        request = manual.resolve(selection, VARIABLES, 'owner/repo', self.selector)
        saved = contract.loads(json.dumps(request))
        contract.operation('validate', saved)
        return saved

    def test_issue_and_linked_pr_share_revision_but_own_distinct_targets_and_selections(self):
        issue = GitHub('/preview')
        issue.issue['labels'] = [{'name': 'preview:extension:postgresql'}]
        self.assertTrue(issue.admit())
        selection = issue.selection()
        self.assertEqual(123, selection['preview_pr'])
        self.assertEqual(['postgresql'], selection['extensions'])
        # Use the existing synthetic catalogue receipt at the published-image boundary.
        select = self.selector.select

        def published(name, ref):
            if name == 'postgresql':
                self.assertEqual('published', ref)
                return receipt(name)
            return select(name, ref)

        with patch.object(self.selector, 'select', side_effect=published):
            first = self.resolve(selection)
        second = self.resolve(options(environment_id='pr-123', revision='pr:123', database='postgresql'))
        self.assertEqual(('issue-17', 'pr-123'), (first['environmentId'], second['environmentId']))
        self.assertEqual(first['sourceSha'], second['sourceSha'])
        self.assertEqual(first['deliveries'], second['deliveries'])
        self.assertTrue(set(azure.resource_ids(first).values()).isdisjoint(azure.resource_ids(second).values()))
        self.assertEqual('sqlite', first['database'])
        self.assertNotIn('deploymentProfiles', first)
        self.assertEqual({'server', 'worker', 'extension-postgresql', 'postgres-documents'}, set(contract.images(first)))
        self.assertEqual({'server', 'worker', 'postgres'}, set(contract.images(second)))
        self.assertEqual([GUID, profile_example.WAIT_GUID], [pin['guid'] for pin in second['deploymentProfiles']])

    def test_order_and_shared_source_changes_invalidate_an_admitted_selection(self):
        selection = options(environment_id='pr-123', revision='pr:123')
        original = self.resolve(selection)
        self.assertTrue(profiles.recheck(original, self.selector))
        self.source.body = body([profile_example.WAIT_GUID, GUID])
        with self.assertRaisesRegex(ValueError, 'changed'):
            profiles.recheck(original, self.selector)
        reordered = self.resolve(selection)
        self.assertEqual(original['deploymentProfiles'][::-1], reordered['deploymentProfiles'])
        self.source.files['deploy/bootstrap/profiles/openapi-configuration/10-configuration.yaml'] += '\n'
        with self.assertRaisesRegex(ValueError, 'pins changed'):
            profiles.recheck(reordered, self.selector)

    def test_unready_guest_does_not_confirm_requested_profiles(self):
        request = self.resolve(options(environment_id='pr-123', revision='pr:123'))
        result, metadata, _ = failed_guest(request)
        self.assertTrue(result['administrationReady'])
        self.assertFalse(result['applicationReady'])
        self.assertEqual('unhealthy', result['state'])
        self.assertEqual('not-confirmed', result['bootstrapOutcome'])
        self.assertEqual([], result['deploymentProfiles'])
        self.assertNotIn('appliedDeploymentProfiles', metadata)
