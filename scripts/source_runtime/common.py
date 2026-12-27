"""Read, identify and freeze the current rules checkout."""
import hashlib
import json
import os
from pathlib import Path
import shutil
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


def selected_bazel_version(environment=None):
    """Use an explicit override, otherwise the rules checkout's pin."""
    environment = os.environ if environment is None else environment
    return environment.get('USE_BAZEL_VERSION') or (ROOT / '.bazelversion').read_text().strip()


def validate_bazel_version(state):
    if state.get('bazelVersion') != selected_bazel_version():
        raise ValueError('Bazel version changed; use a fresh output directory')


def selected_bazelisk(environment=None):
    environment = os.environ if environment is None else environment
    executable = environment.get('RULES_MSBUILD_BAZEL') or environment.get('RULES_MSBUILD_BAZELISK') or 'bazelisk'
    resolved = shutil.which(executable, path=environment.get('PATH', os.defpath))
    if resolved is None:
        raise ValueError('Provide RULES_MSBUILD_BAZEL, RULES_MSBUILD_BAZELISK or bazelisk on PATH: ' + executable)
    return Path(resolved).resolve()


def bazel_command(arguments, environment):
    """Select the executable/startup mode and pin this checkout in foreign workspaces."""
    environment['USE_BAZEL_VERSION'] = selected_bazel_version(environment)
    mode = environment.get('RULES_MSBUILD_BAZEL_MODE') or 'server'
    if mode not in ('server', 'batch'):
        raise ValueError('RULES_MSBUILD_BAZEL_MODE must be batch or server')
    startup = arguments[:arguments.index('--')] if '--' in arguments else arguments
    batch = ['--batch'] if mode == 'batch' and arguments[:1] != ['--version'] and '--batch' not in startup else []
    return [str(selected_bazelisk(environment)), *batch, *arguments]


def selected_sdk(environment=None):
    environment = dict(os.environ if environment is None else environment)
    value = environment.get('RULES_MSBUILD_DOTNET_ROOT')
    if not value:
        command = bazel_command(['run', '//tests/suites:dotnet', '--', '--print-sdk-root'], environment)
        value = subprocess.check_output(command, cwd=ROOT, env=environment, text=True).strip()
        if not value or len(value.splitlines()) != 1:
            raise ValueError('Expected one SDK root from //tests/suites:dotnet -- --print-sdk-root')
    sdk = Path(value).expanduser().resolve()
    if not (sdk / ('dotnet.exe' if os.name == 'nt' else 'dotnet')).is_file():
        raise ValueError('RULES_MSBUILD_DOTNET_ROOT points to a missing bootstrap tool: ' + str(sdk))
    return sdk


def tool_version_check(sdk, bazel_version, environment=None):
    expected_sdk = json.loads((ROOT / 'global.json').read_text())['sdk']['version']
    return [
        'bash', '-euo', 'pipefail', '-c',
        'sdk_ver="$("$1" --version | tr -d "\\r")"; test "$sdk_ver" = "$2"; '
        'export USE_BAZEL_VERSION="$4"; bazel_ver="$("$3" --version)"; case "$bazel_ver" in "bazel $4"|"bazel $4- (@non-git)") ;; *) exit 1 ;; esac',
        '_', str(sdk / 'dotnet'), expected_sdk, str(selected_bazelisk(environment)), bazel_version,
    ]
