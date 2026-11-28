"""Check Git trees for machine-specific paths and private artifacts."""

import argparse
from pathlib import PurePosixPath
import re
import subprocess


CHECKS = (
    (re.compile(r'(?<![\w])[A-Za-z]:[/\\]|(?<!\\)\\{2,4}[\w.-]+[/\\]'
                r'|(?<![\w/])/(?:Users|home|mnt|Volumes|media)/[^/\s]'),
     'Machine-specific path. Supply it through local configuration and use a placeholder in examples.'),
    (re.compile(r'-----BEGIN (?:[A-Z ]+ )?PRIVATE KEY-----'
                r'|(?:gh[pousr]_|\bgithub_pat_)[A-Za-z0-9_]{20,}'
                r'|\bsk-(?:proj-)?[A-Za-z0-9_-]{30,}|\b(?:AKIA|ASIA)[A-Z0-9]{16}\b'),
     'Possible credential. Load it from the local environment or the platform secret store.'),
)
LOCAL_DIRS = {'.idea', '.vscode', 'dist', 'state', '__pycache__'}
LOCAL_FILE_TYPES = {'.exe', '.dll', '.msi', '.log', '.gguf', '.pyc', '.pfx', '.pem', '.key'}


def git(*args):
    return subprocess.check_output(['git', *args])


def check_tree(revision):
    tree = git('rev-parse', '--verify', '--end-of-options', revision + '^{tree}').decode().strip()
    failed = False
    for entry in git('ls-tree', '--full-tree', '-r', '-z', tree).split(b'\0'):
        if not entry:
            continue
        attrs, name = entry.split(b'\t', 1)
        _, kind, oid = attrs.split()
        path = PurePosixPath(name.decode('utf-8', errors='replace'))
        filename = path.name.lower()
        if (LOCAL_DIRS.intersection(part.lower() for part in path.parts[:-1])
                or path.suffix.lower() in LOCAL_FILE_TYPES
                or filename == '.env' or filename.startswith('.env.')):
            print(f'{revision} {path} — Local artifact. Remove it from Git and keep it in an ignored directory.')
            failed = True
            continue
        if kind != b'blob':
            continue
        blob = git('cat-file', 'blob', oid.decode())
        if blob.startswith((b'\xff\xfe', b'\xfe\xff')):
            contents = blob.decode('utf-16', errors='replace')
        elif b'\0' in blob:
            continue
        else:
            contents = blob.decode('utf-8', errors='replace')
        for number, line in enumerate(contents.splitlines(), start=1):
            for pattern, fix in CHECKS:
                if pattern.search(line):
                    print(f'{revision} {path}:{number} — {fix}')
                    failed = True
    return not failed


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('revisions', nargs='*', default=['HEAD'])
    args = parser.parse_args()
    clean = all([check_tree(revision) for revision in args.revisions])
    if clean:
        print('Publication check passed.')
    raise SystemExit(0 if clean else 1)
