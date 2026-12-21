"""Offline contracts for the branch CI fallback."""

import copy
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import Mock, call, patch

import branch_conflict


REPOSITORY = 'owner/project'
BRANCH = 'feature/conflict+fix'
PUSHED_SHA = 'a' * 40
BASE_SHA = 'b' * 40


class BranchConflictTests(unittest.TestCase):
    def setUp(self):
        self.pull = {'number': 42, 'state': 'open', 'mergeable': False,
                     'head': {'ref': BRANCH, 'sha': PUSHED_SHA, 'repo': {'full_name': REPOSITORY}},
                     'base': {'ref': 'main', 'sha': BASE_SHA, 'repo': {'full_name': REPOSITORY}}}
        self.sleep = Mock()

    def confirm(self, api):
        return branch_conflict.conflicting_base_sha(REPOSITORY, BRANCH, PUSHED_SHA, api, self.sleep)

    def test_confirmed_conflict_uses_the_live_base_of_the_exact_pushed_head(self):
        pending = {**self.pull, 'mergeable': None}
        api = Mock(side_effect=[[self.pull], pending, self.pull])
        self.assertEqual(BASE_SHA, self.confirm(api))
        self.assertEqual([call('repos/owner/project/pulls', 'state=open', 'base=main', f'head=owner:{BRANCH}'),
                          call('repos/owner/project/pulls/42'), call('repos/owner/project/pulls/42')], api.call_args_list)
        self.sleep.assert_called_once_with(branch_conflict.RETRY_SECONDS)

    def test_mergeable_pr_needs_no_fallback_even_if_branch_rules_block_merging(self):
        api = Mock(side_effect=[[self.pull], {**self.pull, 'mergeable': True, 'mergeable_state': 'blocked'}])
        self.assertIsNone(self.confirm(api))
        self.sleep.assert_not_called()

    def test_missing_pr_or_pr_from_another_repository_needs_no_fallback(self):
        fork = copy.deepcopy(self.pull)
        fork['head']['repo']['full_name'] = 'fork/project'
        for candidates in ([], [fork]):
            with self.subTest(candidates=candidates):
                api = Mock(return_value=candidates)
                self.assertIsNone(self.confirm(api))
                self.assertEqual(1, api.call_count)

    def test_closed_or_retargeted_pr_needs_no_fallback(self):
        retargeted = copy.deepcopy(self.pull)
        retargeted['base']['ref'] = 'release'
        for pull in ({**self.pull, 'state': 'closed'}, retargeted):
            with self.subTest(pull=pull):
                self.assertIsNone(self.confirm(Mock(side_effect=[[self.pull], pull])))

    def test_unknown_mergeability_and_conflicts_on_other_commits_never_enable_fallback(self):
        other_head = {**self.pull['head'], 'sha': 'c' * 40}
        for pull in ({**self.pull, 'mergeable': None}, {**self.pull, 'head': other_head}):
            with self.subTest(pull=pull):
                self.sleep.reset_mock()
                api = Mock(side_effect=[[self.pull], *([pull] * branch_conflict.ATTEMPTS)])
                self.assertIsNone(self.confirm(api))
                self.assertEqual(branch_conflict.ATTEMPTS + 1, api.call_count)
                self.assertEqual(branch_conflict.ATTEMPTS - 1, self.sleep.call_count)

    def test_api_failure_cannot_enable_fallback(self):
        api = Mock(side_effect=[[self.pull], RuntimeError('API unavailable')])
        with self.assertRaisesRegex(RuntimeError, 'API unavailable'):
            self.confirm(api)

    def test_malformed_base_never_becomes_a_workflow_output(self):
        pull = {**self.pull, 'base': {**self.pull['base'], 'sha': 'not-a-commit'}}
        api = Mock(side_effect=[[self.pull], pull])
        with self.assertRaisesRegex(ValueError, 'invalid PR base commit'):
            self.confirm(api)

    def test_output_is_written_only_for_a_confirmed_conflict(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / 'output'
            env = {'GITHUB_REPOSITORY': REPOSITORY, 'GITHUB_REF_NAME': BRANCH, 'GITHUB_SHA': PUSHED_SHA,
                   'GITHUB_OUTPUT': str(output)}
            with patch.dict(os.environ, env), patch('builtins.print'), \
                    patch.object(branch_conflict, 'conflicting_base_sha', side_effect=[None, BASE_SHA]) as confirm:
                branch_conflict.main()
                self.assertFalse(output.exists())
                branch_conflict.main()
            confirm.assert_called_with(REPOSITORY, BRANCH, PUSHED_SHA)
            self.assertEqual(f'base-sha={BASE_SHA}\n', output.read_text())


class WorkflowContractTests(unittest.TestCase):
    def test_conflict_probe_is_a_step_in_the_normal_classification_job(self):
        root = Path(__file__).resolve().parents[2]
        source = (root / '.github/workflows/ci.yml').read_text(encoding='utf-8')
        changes = source.split('\n  changes:\n', 1)[1].split('\n  windows-host-lifecycle:\n', 1)[0]
        job, _, steps = changes.partition('\n    steps:\n')
        self.assertNotIn('\n    needs:', job)
        self.assertNotIn('\n    if:', job)
        self.assertIn('id: confirm', steps)
        self.assertIn('run: python3 scripts/ci/branch_conflict.py', steps)
        self.assertIn('CONFLICT_BASE_SHA: ${{ steps.confirm.outputs.base-sha }}', steps)


if __name__ == '__main__':
    unittest.main()
