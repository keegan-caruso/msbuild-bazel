"""Bazel startup and execution logs for disposable graph fixtures."""
import json
import os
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
