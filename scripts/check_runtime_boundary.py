"""Keep the installed widget and its backend within the compiled C# application."""

import argparse
from pathlib import PurePosixPath
import re
import subprocess


PYTHON = re.compile(r'\bpython\w*\b|\.py\b|\bpyw?\.exe\b|["\']pyw?["\']', re.IGNORECASE)


def git(*args):
    return subprocess.check_output(['git', *args], encoding='utf-8')


def check(revision):
    tree = git('rev-parse', '--verify', '--end-of-options', revision + '^{tree}').strip()
    paths = git('ls-tree', '-r', '--name-only', tree, '--', 'backend', 'widget', 'installer').splitlines()
    errors = []
    for filename in paths:
        path = PurePosixPath(filename)
        if path.parts[0] in {'backend', 'widget'} and path.suffix not in {'.cs', '.manifest'}:
            errors.append(f'{path}: implement production code in C#. Put development scripts under tests/ or scripts/.')
        if path.suffix in {'.cs', '.ps1'}:
            for line_number, line in enumerate(git('show', f'{tree}:{path}').splitlines(), start=1):
                if PYTHON.search(line):
                    errors.append(f'{path}:{line_number}: use the compiled --backend mode. Keep interpreters out of production.')
        if path == PurePosixPath('installer/installer.iss'):
            section = None
            installed_files = 0
            for line_number, line in enumerate(git('show', f'{tree}:{path}').splitlines(), start=1):
                line = line.strip()
                if line.startswith('['):
                    section = line.casefold()
                if section == '[files]' and line.casefold().startswith('source:'):
                    if re.match(r'^Source:\s*"InklingWidget\.exe"\s*;', line, re.IGNORECASE):
                        installed_files += 1
                    else:
                        errors.append(f'{path}:{line_number}: package only the compiled InklingWidget.exe in [Files].')
            if installed_files != 1:
                errors.append(f'{path}: [Files] must contain one InklingWidget.exe entry.')
    for error in errors:
        print(error)
    return not errors


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('revision', nargs='?', default='HEAD')
    args = parser.parse_args()
    if not check(args.revision):
        raise SystemExit(1)
    print('Native runtime boundary verified.')
