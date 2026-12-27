"""Host commands and explicit platform choices for disposable graph fixtures."""
from contextlib import contextmanager
import hashlib
import json
import ntpath
import os
import platform
import shutil
import subprocess
import tempfile
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
WINDOWS = os.name == 'nt'


def bazel_startup(*arguments):
    executable = (os.environ.get('RULES_MSBUILD_BAZEL') or os.environ.get('RULES_MSBUILD_BAZELISK')
                  or ('bazelisk.exe' if WINDOWS else 'bazelisk'))
    command = [executable]
    if WINDOWS and Path(executable).suffix.lower() == '.sh':
        bash = os.environ.get('RULES_MSBUILD_BASH')
        if not bash:
            raise ValueError('Set RULES_MSBUILD_BAZEL to the native pinned executable, or set RULES_MSBUILD_BASH for a shell launcher')
        command.insert(0, bash)
    if arguments[:1] != ('--version',):
        mode = os.environ.get('RULES_MSBUILD_BAZEL_MODE') or 'server'
        if mode not in ('server', 'batch'):
            raise ValueError('RULES_MSBUILD_BAZEL_MODE must be batch or server')
        startup = arguments[:arguments.index('--')] if '--' in arguments else arguments
        if mode == 'batch' and '--batch' not in startup:
            command.append('--batch')
    return command + [str(argument) for argument in arguments]


def bazel_environment(*, rules_root=ROOT, **overrides):
    environment = dict(os.environ, **overrides)
    # Native Bazelisk runs from disposable workspaces without this repo's pin.
    environment['USE_BAZEL_VERSION'] = environment.get('USE_BAZEL_VERSION') or (rules_root / '.bazelversion').read_text().strip()
    return environment


def digest(path):
    """Return the lowercase SHA-256 hex digest of a file."""
    value = hashlib.sha256()
    with Path(path).open('rb') as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b''):
            value.update(block)
    return value.hexdigest()


def iter_execution_log(path):
    """Yield decoded JSON objects from a Bazel execution log in O(N) time."""
    text = Path(path).read_text(encoding='utf-8')
    decoder = json.JSONDecoder()
    index, length = 0, len(text)
    while index < length:
        while index < length and text[index].isspace():
            index += 1
        if index >= length:
            break
        record, index = decoder.raw_decode(text, index)
        yield record


def read_execution_log(path):
    """Return all decoded JSON objects from a Bazel execution log."""
    return list(iter_execution_log(path))


def sdk_declarations(name='dotnet', version='10.0.400', extra_toolchains=()):
    """Acquire the fixture platform's verified SDK and register its toolchains."""
    system = {'Darwin': 'osx', 'Linux': 'linux', 'Windows': 'win'}.get(platform.system())
    cpu = {'arm64': 'arm64', 'aarch64': 'arm64', 'x86_64': 'x64', 'amd64': 'x64'}.get(platform.machine().lower())
    if not system or not cpu:
        raise ValueError('Unsupported fixture SDK platform')
    return '\n'.join([
        'dotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")',
        'dotnet.sdk(name=' + json.dumps(name) + ',version=' + json.dumps(version) + ',platforms=' + json.dumps([system + '-' + cpu]) + ')',
        'use_repo(dotnet,' + json.dumps(name) + ')',
        'register_toolchains(' + ','.join(json.dumps(x) for x in [*extra_toolchains, '@' + name + '//:all']) + ')',
        '',
    ])


def sdk_declaration(name='dotnet', *, global_json=None, version=None):
    if (global_json is None) == (version is None):
        raise ValueError('Choose one SDK version or global.json')
    attributes = {'name': name, 'global_json' if global_json is not None else 'version': global_json if global_json is not None else version}
    if WINDOWS:
        # Windows support is opt-in; do not change the extension's release defaults.
        architecture = platform.machine().lower()
        platforms = {'amd64': 'win-x64', 'x86_64': 'win-x64', 'arm64': 'win-arm64', 'aarch64': 'win-arm64'}
        if architecture not in platforms:
            raise ValueError('Unsupported Windows fixture architecture: ' + architecture)
        attributes['platforms'] = [platforms[architecture]]
    return 'dotnet.sdk(' + ','.join(key + '=' + json.dumps(value) for key, value in attributes.items()) + ')\n'


def assert_no_host_paths(value, *roots):
    """Inspect decoded report strings so Windows JSON escaping cannot hide a leak."""
    prefixes = [str(root).replace('\\', '/') for root in roots]
    def inspect(item):
        if isinstance(item, dict):
            for key, value in item.items():
                inspect(key)
                inspect(value)
        elif isinstance(item, (list, tuple)):
            for value in item:
                inspect(value)
        elif isinstance(item, str):
            text = item.replace('\\', '/')
            for prefix in prefixes:
                assert (prefix.casefold() not in text.casefold() if WINDOWS else prefix not in text), item
    inspect(value)


def stage_tool_replay(workspace, replay, layout):
    """Recreate the fixture's declared inputs without reading private graph staging."""
    shutil.copytree(workspace / 'App', replay / 'App', ignore=shutil.ignore_patterns('bin', 'obj'))
    shutil.copy(workspace / 'global.json', replay)
    bindings = json.loads((workspace / 'graph.generated.json').read_text())['ToolProperties']
    shutil.copytree(layout, replay / '.graph-tools/0')
    (replay / '.graph-tools/bindings.json').write_text(json.dumps(bindings))
    for path in (replay / '.graph-tools').rglob('*'):
        path.chmod(path.stat().st_mode | 0o200)


def _cleanup_path(path):
    if not WINDOWS:
        return path
    absolute = ntpath.abspath(path)
    if absolute.startswith('\\\\?\\'):
        return absolute
    return '\\\\?\\UNC\\' + absolute[2:] if absolute.startswith('\\\\') else '\\\\?\\' + absolute


@contextmanager
def temporary_directory(*, prefix):
    """Keep ordinary fixture paths; delete owned Windows trees without MAX_PATH."""
    temporary = tempfile.TemporaryDirectory(prefix=prefix)
    try:
        yield temporary.name
    finally:
        # TemporaryDirectory performs its usual read-only/error handling. Only
        # its deletion path changes; Bazel and MSBuild never receive this form.
        temporary.name = _cleanup_path(temporary.name)
        temporary.cleanup()


class BazelWorkspace:
    """Disposable Bazel consumer workspace runner with receipt logging and safe shutdown."""

    def __init__(self, directory, output_base, *, flags=(), startup_flags=(), timeout=1200,
                 log_dir=None, write_receipts=True, startup_fn=None, env_fn=None, runner=None):
        self.directory = Path(directory).resolve()
        self.log_dir = self.directory if log_dir is None else Path(log_dir).resolve()
        self._startup_fn = bazel_startup if startup_fn is None else startup_fn
        self._env_fn = bazel_environment if env_fn is None else env_fn
        self._runner = subprocess.run if runner is None else runner
        self.startup = self._startup_fn('--ignore_all_rc_files', *startup_flags, '--output_base=' + str(output_base))
        self.flags = list(flags)
        self.timeout = timeout
        self.write_receipts = write_receipts
        self.receipts = []

    def command(self, name, arguments, *, cwd=None, env=None, success=True, split_stderr=False):
        args = [str(x) for x in arguments]
        started = time.monotonic()
        result = self._runner(
            args,
            cwd=self.directory if cwd is None else cwd,
            env=self._env_fn() if env is None else env,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE if split_stderr else subprocess.STDOUT,
            timeout=self.timeout,
        )
        (self.log_dir / (name + '.log')).write_bytes(result.stdout + (result.stderr or b''))
        self.receipts.append(dict(name=name, exitCode=result.returncode, seconds=round(time.monotonic() - started, 3)))
        if self.write_receipts:
            (self.log_dir / 'receipts.json').write_text(json.dumps(self.receipts, indent=2) + '\n', encoding='utf-8')
        if (result.returncode == 0) != success:
            raise RuntimeError(name + ' returned unexpected exit status; see log')
        return result.stdout.decode(errors='replace')

    @staticmethod
    def arguments(startup, arguments, *, flags=(), execution_log=None):
        """Keep all Bazel options ahead of the first target-argument separator."""
        options = list(flags)
        if execution_log is not None:
            options.append('--execution_log_json_file=' + str(execution_log))
        args = list(arguments)
        boundary = args.index('--') if '--' in args else len(args)
        return [*startup, *args[:boundary], *options, *args[boundary:]]

    @staticmethod
    def capture(startup, directory, *, env=None, timeout=None, stdout_only=False):
        """Bind a lightweight runner for disposable probes without receipt files."""
        def run(*args, success=True):
            result = subprocess.run(BazelWorkspace.arguments(startup, args), cwd=directory,
                                    env=bazel_environment() if env is None else env, text=True,
                                    capture_output=True, timeout=timeout)
            if (result.returncode == 0) != success:
                raise RuntimeError(result.stdout + result.stderr)
            return result.stdout.strip() if stdout_only else result.stdout + result.stderr
        return run

    def bazel(self, name, *arguments, extra=(), cwd=None, env=None, success=True, split_stderr=False,
              include_flags=True, execution_log=None):
        cmd = self.arguments(self.startup, [*arguments, *extra], flags=self.flags if include_flags else (),
                             execution_log=execution_log)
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
