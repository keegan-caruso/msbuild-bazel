"""Compare the managed and Native AOT quickstart using local or released tools."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess

from fixture_host import ROOT, WINDOWS, bazel_environment, bazel_startup, iter_execution_log, sdk_declaration


def verify_publish(tools, rid):
    suffix = '.exe' if WINDOWS else ''
    names = ['Tooling' + suffix, 'ArtifactTools' + suffix]
    if (tools / ('BuildLauncher' + suffix)).exists():
        names.append('BuildLauncher' + suffix)
    sums = (tools / 'SHA256SUMS').read_text().splitlines()
    if {p.name for p in tools.iterdir()} != {*names, 'SHA256SUMS'}:
        raise ValueError('Expected standalone executables and SHA256SUMS')
    for name in names:
        data = (tools / name).read_bytes()
        # GNU coreutils writes '*' for binary mode on Windows.
        digest = hashlib.sha256(data).hexdigest()
        if len(sums) != len(names) or not any(digest + marker + name in sums for marker in ('  ', ' *')):
            raise ValueError('Invalid publish checksum for ' + name)
        if WINDOWS:
            # Windows can emulate another CPU. Check the PE header before running.
            offset, = struct.unpack_from('<I', data, 0x3c)
            signature, machine = struct.unpack_from('<4sH', data, offset)
            expected = {'win-x64': 0x8664, 'win-arm64': 0xaa64}[rid]
            if data[:2] != b'MZ' or signature != b'PE\0\0' or machine != expected:
                raise ValueError('Wrong PE architecture for ' + name)
    env = bazel_environment()
    if not env.get('RULES_MSBUILD_DOTNET_ROOT') and not env.get('DOTNET_ROOT'):
        env['DOTNET_ROOT'] = subprocess.check_output(
            bazel_startup('run', '//tests/suites:dotnet', '--', '--print-sdk-root'), cwd=ROOT, env=env, text=True).strip()
    subprocess.run([tools / names[0], ROOT, 'check', '--toolchain-only'], cwd=ROOT, check=True, env=env)


def compare(directory, tools, rid, archive=None, released=False):
    verify_publish(tools, rid)
    workspace = directory / 'app'
    shutil.copytree(ROOT / 'examples/quickstart', workspace, ignore=shutil.ignore_patterns('bazel-*', 'bin', 'obj'))
    module = workspace / 'MODULE.bazel'
    text = module.read_text().replace('"../msbuild-bazel"', json.dumps(str(ROOT)))
    module.write_text(text[:text.index('dotnet.sdk(')] + sdk_declaration(global_json='//:global.json') + text[text.index('use_repo('):])
    build = workspace / 'BUILD.bazel'
    build.write_text('load("@rules_msbuild//msbuild:defs.bzl", "msbuild_layout")\n' + build.read_text() +
                     '\nmsbuild_layout(name="layout", paths={"global.json": "sdk.json"})\n')

    if not WINDOWS:
        with build.open('a') as stream:
            stream.write('app_graph(name="split", runner=":graph_runner", split_outputs=True)\n'
                         'msbuild_graph_binary(name="split_app", graph=":split", project="App/App.csproj", native_runfiles=True)\n')

    environment = bazel_environment()

    managed = True

    def bazel(*args):
        if managed and args[0] != 'shutdown':
            args = (args[0], '--@rules_msbuild//msbuild:native_helpers=false', *args[1:])
        subprocess.run(bazel_startup('--output_base=' + str(directory / 'base'), *args),
                       cwd=workspace, env=environment, check=True)

    def check(mode):
        log = directory / (mode + '.json')
        targets = ['//:app', '//:tests', '//:layout', '//:sync']
        if WINDOWS and mode == 'native':
            targets.append('//:cached')
        if not WINDOWS:
            targets.append('//:split_app')
        bazel('build', *targets, '--execution_log_json_file=' + str(log), '--jobs=2')
        bazel('run', '//:sync', '--', '--check')
        bazel('test', '//:tests', '--test_output=errors')
        bazel('run', '//:app')
        if WINDOWS and mode == 'native':
            bazel('run', '//:app', '--', 'both " and \' quotes')
            bazel('run', '//:cached')
            bazel('run', '//:cached', '--', '--check')
        if not WINDOWS:
            bazel('run', '//:split_app')
        output = workspace / 'bazel-bin'
        assert (output / 'layout.layout/sdk.json').read_bytes() == (workspace / 'global.json').read_bytes()
        files = {str(file.relative_to(output)): hashlib.sha256(file.read_bytes()).hexdigest()
                 for file in output.rglob('*') if file.is_file() and file.name in ('App.dll', 'Library.dll', 'Tests.dll')}
        assert {'App.dll', 'Tests.dll', 'Library.dll'} <= {Path(name).name for name in files}, files
        return files

    try:
        if not WINDOWS:
            # A split runfiles tree allows only declared metadata beside the assembly.
            project = workspace / 'App/App.csproj'
            project.write_text(project.read_text().replace('</PropertyGroup>', '<UseAppHost>false</UseAppHost></PropertyGroup>'))
            bazel('run', '//:sync')
        baseline = check('managed')
        managed = False
        layout, = [a for a in iter_execution_log(directory / 'managed.json') if a['mnemonic'] == 'MSBuildLayout']
        if Path(layout['commandArgs'][1]).name != 'ArtifactTools.dll':
            raise ValueError('Expected managed ArtifactTools with native helpers disabled')
        if archive:
            digest = hashlib.sha256(archive.read_bytes()).hexdigest()
            with module.open('a') as stream:
                stream.write('\nnative_tools_archive = use_repo_rule("@rules_msbuild//msbuild:native_tools.bzl", "native_tools_archive")\n'
                             f'native_tools_archive(name="native", runtime_identifier="{rid}", '
                             f'urls=["{archive.resolve().as_uri()}"], sha256="{digest}")\n'
                             'register_toolchains("@native//:tools")\n')
        elif not released:
            suffix = '.exe' if WINDOWS else ''
            shutil.copy2(tools / ('ArtifactTools' + suffix), workspace)
            build.write_text('load("@rules_msbuild//msbuild:native_tools.bzl", "msbuild_native_tools")\n' + build.read_text() +
                             f'\nmsbuild_native_tools(name="tools", runtime_identifier="{rid}", artifact_tools="ArtifactTools{suffix}")\n')
            module.write_text(module.read_text() + '\nregister_toolchains("//:tools")\n')
        if WINDOWS:
            # Force a fresh server without Bash or a host SDK in its search path.
            bazel('shutdown')
            root = Path(os.environ['SystemRoot'])
            environment['PATH'] = os.pathsep.join(map(str, [root / 'System32', root]))
            environment['BAZEL_SH'] = str(directory / 'missing-bash.exe')
            for name in ('DOTNET_ROOT', 'RULES_MSBUILD_DOTNET_ROOT'):
                environment.pop(name, None)
            with build.open('a') as stream:
                stream.write('msbuild_sync(name="cached", projects=["App/App.csproj", "Tests/Tests.csproj"], '
                             'srcs=glob(["**/*.cs", "**/*.csproj", "global.json"]))\n')
        result = check('native')
        assert result == baseline, (result, baseline)
        if released:
            # The managed baseline must not fetch an unrelated platform archive.
            fetched, = (directory / 'base/external').glob('*+released_tools+*/RID')
            if fetched.read_text().strip() != rid:
                raise ValueError('Bazel selected a different execution platform')
            for path in tools.iterdir():
                if path.read_bytes() != (fetched.parent / path.name).read_bytes():
                    raise ValueError('Published tool mismatch: ' + path.name)
        actions = {}
        for action in iter_execution_log(directory / 'native.json'):
            actions.setdefault(action['mnemonic'], set()).add(Path(action['commandArgs'][0]).stem)
        launcher_stem = 'BuildLauncher' if (tools / ('BuildLauncher' + ('.exe' if WINDOWS else ''))).exists() else 'ArtifactTools'
        expected = ['MSBuildGraph', 'MSBuildGraphBootstrap', 'MSBuildSyncBootstrap', 'MSBuildGraphRuntime']
        if WINDOWS and launcher_stem == 'BuildLauncher':
            expected.append('DotnetSdkRuntime')
        else:
            if not WINDOWS:
                expected.append('MSBuildRunfilesMetadata')
            assert 'DotnetSdkRuntime' not in actions, actions
        for name in expected:
            assert actions.get(name) == {launcher_stem}, actions
        assert actions.get('MSBuildLayout') == {'ArtifactTools'}, actions
        if WINDOWS:
            assert actions.get('MSBuildNativeLauncher') == {launcher_stem}, actions
            assert actions.get('MSBuildSyncPrepare') == {'dotnet'}, actions
            assert 'MSBuildShellLauncher' not in actions, actions
        assert 'MSBuildRunnerBootstrap' not in actions, actions
        print('Matched', len(result), 'assembly paths.', actions)
    finally:
        bazel('shutdown')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path)
    parser.add_argument('tools', type=Path)
    parser.add_argument('rid')
    delivery = parser.add_mutually_exclusive_group()
    delivery.add_argument('--released', action='store_true', help='use the default registered release without a local override')
    delivery.add_argument('--archive', type=Path, help='exercise the packaged toolchain instead of loose executable labels')
    args = parser.parse_args()
    if any((root / '.git').exists() for root in args.directory.resolve().parents):
        parser.error('Use a fresh directory outside Git to exclude checkout metadata from assembly hashes')
    args.directory.mkdir(parents=True)
    compare(args.directory.resolve(), args.tools.resolve(), args.rid, args.archive, args.released)
