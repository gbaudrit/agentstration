"""Confirm that GitHub reports a conflict for the exact pushed PR head."""

import json
import os
import re
import subprocess
import time


ATTEMPTS = 5
RETRY_SECONDS = 3
SHA = re.compile(r'[0-9a-f]{40}')


def github_api(path, *fields):
    args = ['gh', 'api', '--method', 'GET', path]
    for field in fields:
        args.extend(('--raw-field', field))
    return json.loads(subprocess.check_output(args, timeout=10))


def matches_branch(pull, repository, branch):
    head, base = pull['head'], pull['base']
    return (pull['state'] == 'open'
            and head['ref'] == branch and base['ref'] == 'main'
            and (head['repo'] or {}).get('full_name', '').lower() == repository
            and (base['repo'] or {}).get('full_name', '').lower() == repository)


def conflicting_base_sha(repository, branch, pushed_sha, api=github_api, sleep=time.sleep):
    repository = repository.lower()
    owner = repository.split('/')[0]
    endpoint = f'repos/{repository}/pulls'
    pulls = api(endpoint, 'state=open', 'base=main', f'head={owner}:{branch}')
    for candidate in pulls:
        if matches_branch(candidate, repository, branch):
            break
    else:
        return None

    for attempt in range(ATTEMPTS):
        pull = api(f"{endpoint}/{candidate['number']}")
        if not matches_branch(pull, repository, branch):
            return None
        if pull['head']['sha'] == pushed_sha and pull['mergeable'] is not None:
            if pull['mergeable'] is not False:
                return None
            base_sha = pull['base']['sha']
            if not SHA.fullmatch(base_sha):
                raise ValueError('GitHub returned an invalid PR base commit.')
            return base_sha
        if attempt + 1 < ATTEMPTS:
            sleep(RETRY_SECONDS)
    return None


def main():
    base_sha = conflicting_base_sha(os.environ['GITHUB_REPOSITORY'], os.environ['GITHUB_REF_NAME'],
                                   os.environ['GITHUB_SHA'])
    if base_sha is None:
        print('GitHub did not confirm a merge conflict for this pushed PR head.')
        return
    with open(os.environ['GITHUB_OUTPUT'], 'a', encoding='utf-8') as output:
        output.write(f'base-sha={base_sha}\n')
    print('GitHub confirmed a merge conflict. Running validation on the pushed commit.')


if __name__ == '__main__':
    main()
