"""Acquire pinned runtime sources through Bazel's repository cache."""
import json
import os
from pathlib import Path
import subprocess

from .common import bazel_command


def acquire_archives(base, pins, environment=None, log=None):
    """Resolve each filename to a verified http_file in this private output base."""
    workspace = base / 'source-acquisition'
    workspace.mkdir(exist_ok=True)
    module = ['module(name="runtime_source_acquisition")',
              'http_file=use_repo_rule("@bazel_tools//tools/build_defs/repo:http.bzl","http_file")']
    labels = []
    for index, (name, pin) in enumerate(pins.items()):
        if not name or Path(name).name != name or name == '..':
            raise ValueError('Expected a single archive filename')
        repo = 'archive_' + str(index)
        module.append(f'http_file(name="{repo}",url={json.dumps(pin["url"])},'
                      f'sha256={json.dumps(pin["sha256"])},downloaded_file_path={json.dumps(name)})')
        labels.append('@' + repo + '//file')
    (workspace / 'MODULE.bazel').write_text('\n'.join(module) + '\n')
    (workspace / 'BUILD.bazel').write_text('filegroup(name="source",srcs=' + json.dumps(labels) + ')\n')
    output = base.resolve() / 'source-acquisition-bazel'
    # One invocation per acquisition. Do not leave a server in a temporary workspace.
    env = dict(os.environ if environment is None else environment, RULES_MSBUILD_BAZEL_MODE='batch')
    command = bazel_command(['--nosystem_rc', '--nohome_rc', '--noworkspace_rc',
                             '--output_base=' + str(output), 'cquery', '//:source', '--output=files'], env)
    result = subprocess.check_output(command, cwd=workspace, env=env, text=True, stderr=log)
    # Repository inputs exist before Bazel creates the execroot symlink forest.
    files = {}
    for path in result.splitlines():
        name = Path(path).name
        if not path.startswith('external/') or '..' in Path(path).parts or name not in pins or name in files:
            raise ValueError('Unexpected Bazel repository artifact: ' + path)
        files[name] = (output / path).resolve(strict=True)
    if files.keys() != pins.keys():
        raise ValueError('Incomplete Bazel source acquisition')
    return files


def acquire_source(base, source, environment, supplied=None):
    pin = dict(source, url=supplied.resolve().as_uri()) if supplied else source
    with (base / 'reports/source-acquisition.log').open('w') as log:
        return acquire_archives(base, {'runtime.tar.gz': pin}, environment, log)['runtime.tar.gz']
