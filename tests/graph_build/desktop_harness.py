"""Shared portable helpers and disposable Bazel workspace runner for desktop fixtures."""
import csv
import io
import json
import ntpath
import os
from pathlib import Path, PurePosixPath
import platform
import re
import shutil

from fixture_host import BazelWorkspace, ROOT, digest, iter_execution_log, read_execution_log

__all__ = [
    'BazelWorkspace',
    'ROOT',
    'copy_runtime',
    'digest',
    'inventory',
    'iter_execution_log',
    'python_pins',
    'read_execution_log',
    'relative',
    'require_windows',
    'sdk_version',
]


def relative(value):
    """Validate and return a portable relative POSIX asset path."""
    if not isinstance(value, str) or not value or '\\' in value or ':' in value:
        raise ValueError('Expected a portable relative asset path: ' + str(value))
    path = PurePosixPath(value)
    if path.is_absolute() or any(part in ['', '.', '..'] for part in value.split('/')):
        raise ValueError('Expected a portable relative asset path: ' + value)
    return path


def inventory(text, root):
    root = root.replace(chr(92), '/').rstrip('/')
    if not ntpath.splitdrive(root)[0] or not ntpath.isabs(root):
        raise ValueError('Inventory root must be an absolute Windows path')
    relative(root.split(':', 1)[-1].lstrip('/'))
    reader = csv.DictReader(io.StringIO(text))
    if reader.fieldnames != ['Algorithm', 'Hash', 'Path']:
        raise ValueError('Expected Algorithm,Hash,Path inventory header')
    result = {}
    for row in reader:
        if None in row or any(value is None for value in row.values()):
            raise ValueError('Malformed inventory row')
        path = row['Path'].replace(chr(92), '/')
        if not path.casefold().startswith(root.casefold() + '/'):
            raise ValueError('Inventory path is outside the explicit root: ' + path)
        path = str(relative(path[len(root) + 1:]))
        sha256 = row['Hash'].lower()
        if row['Algorithm'].upper() != 'SHA256' or not re.fullmatch('[0-9a-f]{64}', sha256):
            raise ValueError('Expected SHA256 inventory entry: ' + path)
        key = path.casefold()
        if key in result:
            raise ValueError('Duplicate or case-colliding inventory path: ' + path)
        result[key] = dict(path=path, sha256=sha256)
    return result


def copy_runtime(source, destination):
    """Make a writable negative-control copy of read-only Bazel products."""
    destination = Path(destination)
    shutil.copytree(source, destination, copy_function=shutil.copyfile)
    for path in [destination] + list(destination.rglob('*')):
        path.chmod(0o755 if path.is_dir() else 0o644)


def require_windows():
    """Require a native Windows x64 execution host."""
    if os.name != 'nt' or platform.machine().lower() not in ['amd64', 'x86_64']:
        raise ValueError('run requires native Windows x64; prepare and portable tests work on other hosts')


def sdk_version(rules=ROOT):
    """Read the pinned .NET SDK version from global.json."""
    global_json = Path(rules) / 'global.json'
    if global_json.is_file():
        data = json.loads(global_json.read_text(encoding='utf-8'))
        version = data.get('sdk', {}).get('version')
        if isinstance(version, str) and version:
            return version
    return '11.0.100'


def python_pins(rules=ROOT):
    """Read the pinned rules_python version and Python toolchain version from MODULE.bazel."""
    module = Path(rules) / 'MODULE.bazel'
    if module.is_file():
        text = module.read_text(encoding='utf-8')
        rules_match = re.search(r'bazel_dep\(\s*name\s*=\s*"rules_python"\s*,\s*version\s*=\s*"([^"]+)"', text)
        version_match = re.search(r'python\.toolchain\(\s*python_version\s*=\s*"([^"]+)"', text)
        if rules_match and version_match:
            return rules_match.group(1), version_match.group(1)
    return '1.7.0', '3.14'
