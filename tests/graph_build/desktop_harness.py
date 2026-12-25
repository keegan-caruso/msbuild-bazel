"""Shared portable helpers and disposable Bazel workspace runner for desktop fixtures."""
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import platform
import re
import shutil
import subprocess
import time

ROOT = Path(__file__).resolve().parents[2]


def digest(path):
    """Return the lowercase SHA-256 hex digest of a file."""
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def relative(value):
    """Validate and return a portable relative POSIX asset path."""
    if not isinstance(value, str) or not value or '\\' in value or ':' in value:
        raise ValueError('Expected a portable relative asset path: ' + str(value))
    path = PurePosixPath(value)
    if path.is_absolute() or any(part in ['', '.', '..'] for part in value.split('/')):
        raise ValueError('Expected a portable relative asset path: ' + value)
    return path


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


class BazelWorkspace:
    """Disposable Bazel consumer workspace runner with receipt logging and safe shutdown."""

    def __init__(self, directory, output_base, *, flags=(), trace=False, timeout=1200):
        from fixture_host import bazel_startup
        self.directory = Path(directory).resolve()
        self.startup = bazel_startup('--ignore_all_rc_files', '--output_base=' + str(output_base))
        self.flags = list(flags)
        self.trace = trace
        self.timeout = timeout
        self.receipts = []

    def command(self, name, arguments, *, cwd=None, env=None, success=True, split_stderr=False):
        from fixture_host import bazel_environment
        args = [str(x) for x in arguments]
        if self.trace and name in ['sync', 'build']:
            args.append('--execution_log_json_file=' + str(self.directory / (name + '.execution.json')))
        started = time.monotonic()
        result = subprocess.run(
            args,
            cwd=self.directory if cwd is None else cwd,
            env=bazel_environment() if env is None else env,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE if split_stderr else subprocess.STDOUT,
            timeout=self.timeout,
        )
        (self.directory / (name + '.log')).write_bytes(result.stdout + (result.stderr or b''))
        self.receipts.append(dict(name=name, exitCode=result.returncode, seconds=round(time.monotonic() - started, 3)))
        (self.directory / 'receipts.json').write_text(json.dumps(self.receipts, indent=2) + '\n', encoding='utf-8')
        if (result.returncode == 0) != success:
            raise RuntimeError(name + ' returned unexpected exit status; see log')
        return result.stdout.decode(errors='replace')

    def bazel(self, name, *arguments, extra=(), cwd=None, env=None, success=True, split_stderr=False, include_flags=True):
        cmd = self.startup + list(arguments) + (self.flags if include_flags else []) + list(extra)
        return self.command(name, cmd, cwd=cwd, env=env, success=success, split_stderr=split_stderr)

    def bazel_bin(self, name='bin'):
        return Path(self.bazel(name, 'info', 'bazel-bin', split_stderr=True).strip().splitlines()[-1])

    def __enter__(self):
        return self

    def __exit__(self, exc_type, exc, tb):
        try:
            self.bazel('shutdown', 'shutdown', include_flags=False)
        except RuntimeError:
            pass
        return False
