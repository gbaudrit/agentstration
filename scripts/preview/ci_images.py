"""Read-only provenance and component selection gated by required CI validation."""
import re
import preview

IMAGE_JOB = re.compile(r'oci-images \(([a-z][a-z0-9-]{0,31})\) / validate-and-build')


class Waiting(ValueError):
    def __init__(self, message, failed=False):
        super().__init__(message)
        self.failed = failed


def positive(value):
    preview.require(type(value) is int and 1 <= value <= 99999999999999999999, 'Invalid Actions identifier.')
    return value


def items(call, root, path, key):
    result = []
    for page in range(1, 11):
        value = call(root + path + ('&' if '?' in path else '?') + 'per_page=100&page=' + str(page))
        batch = value.get(key)
        preview.require(isinstance(batch, list) and len(batch) <= 100, 'Invalid bounded Actions inventory.')
        result += batch
        if len(batch) < 100:
            return result
    raise ValueError('Actions inventory exceeds its bound.')


def context(repository, call, number, sha, run_id=None, attempt=None, component=None):
    """A missing component job means reuse; a successful component job requires its exact source image."""
    preview.require(preview.SHA.fullmatch(sha), 'Expected an exact PR source SHA.')
    root = 'repos/' + repository
    workflow = call(root + '/actions/workflows/ci.yml')
    ci = None
    for run in items(call, root, '/actions/runs?event=pull_request&head_sha=' + sha, 'workflow_runs'):
        if (run.get('workflow_id') != workflow['id'] or run.get('event') != 'pull_request' or run.get('head_sha') != sha
                or (run.get('head_repository') or {}).get('full_name', '').lower() != repository
                or run.get('pull_requests') and number not in [p.get('number') for p in run['pull_requests']]):
            continue
        if ci is None or positive(run['id']) > ci['id']:
            ci = run
    if not ci:
        raise Waiting('Waiting for the PR CI workflow.')
    ci = call(root + '/actions/runs/' + str(positive(ci['id'])))
    preview.require(ci.get('workflow_id') == workflow['id'] and ci.get('path') == '.github/workflows/ci.yml'
                    and ci.get('event') == 'pull_request' and ci.get('head_sha') == sha
                    and (ci.get('head_repository') or {}).get('full_name', '').lower() == repository
                    and (ci.get('repository') or {}).get('full_name', '').lower() == repository,
                    'CI run does not belong to the selected repository and PR source.')
    preview.require(run_id is None or ci['id'] == run_id, 'A newer CI run superseded this publication.')
    preview.require(attempt is None or ci['run_attempt'] == attempt, 'A newer CI attempt superseded this publication.')
    # The required aggregate owns CI policy; optional jobs and parallel workflows
    # must not turn its successful validation into a publication failure.
    jobs = {}
    for job in items(call, root, '/actions/runs/' + str(ci['id']) + '/jobs?filter=all', 'jobs'):
        name = job.get('name', '')
        if name != 'build-and-test' and not IMAGE_JOB.fullmatch(name):
            continue
        preview.require(job.get('run_id') == ci['id'] and 1 <= positive(job.get('run_attempt')) <= ci['run_attempt'],
                        'CI validation belongs to another run or attempt.')
        positive(job.get('id'))
        previous = jobs.get(name)
        if previous is None or (job['run_attempt'], job['id']) > (previous['run_attempt'], previous['id']):
            jobs[name] = job
    gate = jobs.pop('build-and-test', None)
    if gate is None:
        raise Waiting('Required CI check build-and-test is missing.', failed=ci.get('status') == 'completed')
    if gate.get('status') != 'completed':
        raise Waiting('Waiting for required CI check build-and-test.')
    if gate.get('conclusion') != 'success':
        raise Waiting('Required CI check build-and-test did not succeed; publication is blocked.', failed=True)
    components = {IMAGE_JOB.fullmatch(name)[1]: job for name, job in jobs.items()}
    for job in components.values():
        preview.require(job.get('status') == 'completed' and job.get('conclusion') == 'success'
                        and 1 <= job['run_attempt'] <= ci['run_attempt'], 'A selected OCI validation did not succeed.')
    result = {'run': positive(ci['id']), 'attempt': positive(ci['run_attempt']), 'components': sorted(components)}
    if component is not None:
        preview.require(component in components, 'Unchanged components must reuse a published image, without promotion.')
        name = 'oci-image-' + component + '-' + str(ci['id']) + '-' + str(components[component]['run_attempt'])
        artifacts = [a for a in items(call, root, '/actions/runs/' + str(ci['id']) + '/artifacts', 'artifacts') if a.get('name') == name]
        if not artifacts or artifacts[0].get('expired') is not False:
            raise Waiting('The validated OCI archive is missing or expired. Rerun CI; publication never rebuilds.')
        preview.require(len(artifacts) == 1, 'Ambiguous CI archive.')
        artifact = artifacts[0]
        preview.require(not artifact.get('workflow_run') or artifact['workflow_run'].get('id') == ci['id'], 'Archive belongs to another run.')
        result.update(artifact=positive(artifact['id']), name=name)
    return result
