"""Host commands and explicit platform choices for disposable graph fixtures."""
import hashlib
import json
import os
import platform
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


def sdk_declarations(name='dotnet', version='10.0.405', extra_toolchains=()):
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
