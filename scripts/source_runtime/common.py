"""Read, identify and freeze the current rules checkout."""
import hashlib
import os
from pathlib import Path
import subprocess
import tarfile

from .state import digest

ROOT = Path(__file__).resolve().parents[2]


def rules_identity():
    if (ROOT / '.git').exists():
        paths = subprocess.check_output(['git', 'ls-files', '-z'], cwd=ROOT).decode().split('\0')
        paths = [ROOT / name for name in paths if name]
    else:
        skipped = {'.git', '.tools', '.cache', 'artifacts', 'bin', 'obj', '__pycache__'}
        paths = []
        for directory, folders, files in os.walk(ROOT):
            folders[:] = [name for name in folders if name not in skipped and not name.startswith('bazel-')]
            paths.extend(Path(directory) / name for name in files if not name.endswith('.pyc'))
    value = hashlib.sha256()
    for path in sorted(paths):
        if path.is_symlink() or not path.is_file():
            raise ValueError('Rules snapshot requires independent regular files: ' + str(path))
        value.update(str(path.relative_to(ROOT)).encode() + b'\0' + digest(path).encode() + b'\n')
    return value.hexdigest()


def snapshot_rules(destination, extra_names=()):
    tracked = subprocess.check_output(['git', 'ls-files', '-z'], cwd=ROOT).decode().split('\0')
    names = set(filter(None, tracked)) | set(extra_names)
    with tarfile.open(destination, 'w') as archive:
        def normalize(member):
            member.uid = member.gid = member.mtime = 0
            member.uname = member.gname = ''
            return member
        for name in sorted(names):
            path = ROOT / name
            if not path.is_file() or path.is_symlink():
                raise ValueError('Rules snapshot requires independent regular files: ' + name)
            archive.add(path, arcname=name, recursive=False, filter=normalize)
    return digest(destination)


def selected_bazel_version():
    """Use an explicit override, otherwise the rules checkout's pin."""
    return os.environ.get('USE_BAZEL_VERSION') or (ROOT / '.bazelversion').read_text().strip()


def validate_bazel_version(state):
    if state.get('bazelVersion') != selected_bazel_version():
        raise ValueError('Bazel version changed; use a fresh output directory')
