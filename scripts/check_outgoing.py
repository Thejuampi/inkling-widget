"""Validate every commit introduced by a push or pull request."""

import argparse
import subprocess

from check_publishable import check_tree
from check_runtime_boundary import check as check_runtime


def resolve_commit(revision):
    try:
        return subprocess.check_output(
            ['git', 'rev-parse', '--verify', '--end-of-options', revision + '^{commit}'],
            encoding='utf-8',
            stderr=subprocess.DEVNULL,
        ).strip()
    except subprocess.CalledProcessError as error:
        raise ValueError('Cannot resolve the comparison commits. Fetch both revisions and retry.') from error


def outgoing_commits(base, head):
    tip = resolve_commit(head)
    if len(base) in (40, 64) and set(base) == {'0'}:
        # A newly created ref has no previous tip.
        revisions = [tip]
    else:
        revisions = [tip, '^' + resolve_commit(base)]
    return subprocess.check_output(['git', 'rev-list', '--reverse', *revisions], encoding='utf-8').splitlines()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--base', required=True, help='Previous branch tip or pull request base.')
    parser.add_argument('--head', default='HEAD', help='New branch tip or pull request merge commit.')
    args = parser.parse_args()
    try:
        commits = outgoing_commits(args.base, args.head)
    except ValueError as error:
        parser.exit(1, f'{error}\n')

    clean = True
    for commit in commits:
        if not check_tree(commit):
            clean = False
        if not check_runtime(commit):
            clean = False
    if clean:
        print(f'Outgoing checks passed for {len(commits)} commit(s).')
    return 0 if clean else 1


if __name__ == '__main__':
    raise SystemExit(main())
