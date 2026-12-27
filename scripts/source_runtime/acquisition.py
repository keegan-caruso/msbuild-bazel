"""Acquire pinned runtime and SDK inputs through Bazel's repository cache."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

from .common import ROOT, bazel_command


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


def stage_container_tools(context, manifest, architecture='arm64', with_dotnet=True):
    """Stage pinned Linux tools as plain Docker build inputs through Bazel."""
    if architecture not in ('arm64', 'amd64'):
        raise ValueError('Unsupported container architecture: ' + architecture)
    platform = 'linux-' + ('x64' if architecture == 'amd64' else architecture)
    tools = [('bazelisk', 'bazelisk')] + ([('dotnet.tar.gz', 'dotnet')] if with_dotnet else [])
    pins = {}
    for name, tool in tools:
        record = manifest[tool]
        pin = record.get('platforms', {}).get(platform)
        if pin is None and architecture != 'amd64':
            raise ValueError('Missing pinned container tool: ' + tool + ' ' + platform)
        pins[name] = record if pin is None else pin
    context.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='runtime-container-tools-') as temporary:
        files = acquire_archives(Path(temporary), pins)
        for name, source in files.items():
            shutil.copyfile(source, context / name)
    (context / 'bazelisk').chmod(0o755)


if __name__ == '__main__':
    import argparse
    parser = argparse.ArgumentParser(description='Stage verified Linux tools for Apple container.')
    parser.add_argument('context', type=Path)
    parser.add_argument('architecture', choices=['arm64', 'amd64'])
    parser.add_argument('--bazelisk-only', action='store_true')
    args = parser.parse_args()
    stage_container_tools(args.context, json.loads((ROOT / 'scripts/toolchains.json').read_text()),
                          args.architecture, with_dotnet=not args.bazelisk_only)
