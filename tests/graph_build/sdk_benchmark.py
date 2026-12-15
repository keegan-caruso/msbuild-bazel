"""Run the fan-out application using a Bazel-produced .NET 11 SDK layout."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time
from threading import Event

from fixture_host import ROOT, bazel_environment, bazel_startup
from process_memory import sample_tree

SOURCE = ROOT / 'tests/source_sdk'
MAC_PIN = json.loads((ROOT / 'scripts/toolchains.json').read_text())['dotnet']['platforms']['osx-arm64']['sha256']
VMR_PIN = '993765849ca1f97d64ca1a157b34158b37dc75facff43d41707365dc8724ec85'


def digest(path):
    sha = hashlib.sha256()
    with path.open('rb') as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b''):
            sha.update(block)
    return sha.hexdigest()


def archive_sdk(root, archive, managed, *, core_only=False, lean=False):
    """Use the same extraction action as the producer, with a pinned archive."""
    staged = root / 'sdk.tar.gz'
    shutil.copyfile(archive, staged)
    sha = digest(staged)
    rid = {MAC_PIN: 'osx-arm64', VMR_PIN: 'linux-arm64'}.get(sha)
    if not rid:
        raise ValueError('Expected the pinned macOS ARM64 release or retained Ubuntu ARM64 VMR archive')
    shutil.copyfile(SOURCE / 'source_action.bzl', root / 'source_action.bzl')
    module = root / 'MODULE.bazel'
    module.write_text(module.read_text().split('dotnet = use_extension', 1)[0] +
                      'bazel_dep(name="platforms",version="1.0.0")\n'
                      'register_toolchains("//:built_registered","//:built_native_runtime_registered","//:built_runtime_registered")\n')
    if lean and (not core_only or sha != MAC_PIN):
        raise ValueError('Lean layout requires the pinned macOS Core SDK')
    if core_only and not managed:
        raise ValueError('Core SDK requires a split managed layout')
    options = ',split_frameworks=True' if core_only else ''
    if managed:
        # Inventory the verified archive outside the timer. Only top-level
        # components are passed to the layout rule, which checks extraction.
        names = subprocess.check_output(['tar', '-tzf', staged], text=True).splitlines()
        entries = [name.removeprefix('./') for name in names]

        def children(prefix, directories):
            return sorted(name[len(prefix):].rstrip('/') for name in entries
                          if name.startswith(prefix) and name != prefix and name.endswith('/') == directories
                          and '/' not in name[len(prefix):].rstrip('/'))

        sdk = 'sdk/11.0.100/'
        packs = children('packs/', True)
        aot = [p for p in packs if '.Runtime.NativeAOT.' in p or p.endswith('.ILCompiler')]
        options += (',managed_only=True,sdk_version="11.0.100",sdk_files=' + json.dumps(children(sdk, False)) +
                   ',sdk_directories=' + json.dumps(children(sdk, True)) +
                   ',pack_names=' + json.dumps(packs) + ',native_aot_packs=' + json.dumps(aot))
        # Roslyn and Sdks in the macOS SDK symlink to dotnet-format files.
        if rid == 'osx-arm64':
            options += ',keep_dotnet_tools=True'
        if lean:
            # Retained SDK symlinks into dotnet-format need the compiler
            # and the .NET Framework build host. Check links after extraction.
            prefix = sdk + 'DotnetTools/dotnet-format/'
            entries_to_skip = sorted(set(children(prefix, True) + children(prefix, False)) -
                                     {'BuildHost-net472', 'Microsoft.CodeAnalysis.VisualBasic.dll'})
            options += ',lean_format_exclusions=' + json.dumps(entries_to_skip)
    selection = 'filegroup(name="core",srcs=[":layout"],output_group="core")\n' if core_only else ''
    files = ':core' if core_only else ':layout'
    reuse = 'reuse_sdk_assemblies=True,' if lean else ''
    with (root / 'BUILD.bazel').open('a') as build:
        build.write('load(":source_action.bzl","sdk_layout")\n'
                    'load("@rules_msbuild//msbuild:sdk.bzl","msbuild_sdk")\n'
                    f'sdk_layout(name="layout",archive="sdk.tar.gz"{options})\n'
                    'filegroup(name="dotnet",srcs=[":layout"],output_group="dotnet")\n'
                    f'{selection}msbuild_sdk(name="built",share_native_runtime=True,dotnet=":dotnet",files=["{files}"],'
                    f'{reuse}sdk_version="11.0.100",runtime_version="11.0.0",runtime_identifier="{rid}")\n')
    return {'archiveSha256': sha, 'rid': rid, 'managedOnly': managed}


def source_sdk(root, seed):
    """Reuse declared producer inputs only. Never mutate the seed or its outputs."""
    acquisition = json.loads((seed / 'acquisition.json').read_text())
    pin = json.loads((SOURCE / 'pin-linux-arm64-11.json').read_text())
    if acquisition['sourceRevision'] != pin['sourceRevision'] or acquisition['platform'] != 'linux-arm64':
        raise ValueError('Expected a prepared .NET 11 ARM64 producer')
    module = (seed / 'MODULE.bazel').read_text()
    if 'path=' + json.dumps(str(ROOT)) + ')' not in module:
        raise ValueError('Prepare the producer from the same rules checkout')
    sources = ['sources.tar']
    if 'components' in acquisition:
        sources = ['component_action.bzl']
        for repo in acquisition['components']:
            if not repo or Path(repo).name != repo or '\\' in repo:
                raise ValueError('Unsafe SDK component name')
            sources.extend(['component_' + repo + suffix for suffix in ('.sh', '.tar')])
    for name in [*sources, 'native.tar', 'bootstrap.tar', 'bwrap', 'Driver.csproj', 'Driver.cs',
                 'source_action.bzl', 'runtime_strip.bzl', 'runtime_pack.bzl', 'App.csproj', 'App.cs',
                 'app-contract.json', 'sdk_zstd.py', 'MODULE.bazel.lock']:
        if name in ('MODULE.bazel.lock', 'sdk_zstd.py'):
            if (seed / name).exists():
                shutil.copyfile(seed / name, root / name)
        else:
            (root / name).symlink_to((seed / name).resolve(strict=True))
    (root / 'MODULE.bazel').write_text(module)
    build = root / 'BUILD.bazel'
    build.write_text((seed / 'BUILD.bazel').read_text() + '\n' + build.read_text())
    return acquisition


def measure(command, root):
    # wait4 returns one high-water mark per invocation. RUSAGE_CHILDREN
    # would leak the largest earlier build into the following no-op.
    start = time.monotonic()
    with subprocess.Popen(command, cwd=root, env=bazel_environment()) as child:
        memory = None
        if sys.platform == 'linux':
            done = Event()
            with ThreadPoolExecutor(max_workers=1) as pool:
                sampler = pool.submit(sample_tree, child.pid, done)
                try:
                    _, status, usage = os.wait4(child.pid, 0)
                finally:
                    done.set()
                memory = sampler.result()
        else:
            _, status, usage = os.wait4(child.pid, 0)
        child.returncode = os.waitstatus_to_exitcode(status)
        if child.returncode:
            raise subprocess.CalledProcessError(child.returncode, command)
    return time.monotonic() - start, usage.ru_maxrss * (1 if sys.platform == 'darwin' else 1024), memory


def product_bytes(paths):
    # A symlink contributes its link text, not another copy of its target.
    return sum(f.lstat().st_size for path in paths for f in path.rglob('*')
               if f.is_file() and f.relative_to(path).as_posix() not in ('report.json', 'report.binlog'))


def project_inputs(root, graph):
    """Check the real source tree outside the timer, including unexpected outputs."""
    for name in ('.nuget', '.package-source', '.graph-refs'):
        if (root / name).exists():
            raise AssertionError(f'Generated state escaped the sandbox: {name}')
    folders = {(root / project['path']).parent for project in graph['projects']}
    files = [root / 'global.json', *(path for folder in folders for path in folder.rglob('*'))]
    return {path: digest(path) if path.is_file() else None for path in files}


def cases(sizes):
    total = sum(sizes) + 2 * len(sizes)
    return [('seed', total), ('noop', total), ('Leaf1', total + 1),
            ('Leaf0', total + 1 + len(sizes)), ('Leaf1-api', total + 1 + len(sizes))]


def main():
    from partition_benchmark import SHAPES, actions, prepare

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path)
    inputs = parser.add_mutually_exclusive_group(required=True)
    inputs.add_argument('--source-workspace', type=Path, help='Prepared source_action_prepare.py workspace')
    inputs.add_argument('--archive', type=Path, help='Retained VMR or pinned macOS ARM64 SDK 11.0.100 gzip')
    parser.add_argument('--managed-only', action='store_true')
    parser.add_argument('--shape', choices=SHAPES, default='73')
    parser.add_argument('--plan', choices=['plain', 'whole', 'manual', 'auto', 'paired'], default='auto')
    parser.add_argument('--sandbox-inputs', action='store_true', help='Read declared project files directly in a local Bazel sandbox')
    parser.add_argument('--restricted', action='store_true')
    parser.add_argument('--native-runfiles', action='store_true', help='Check the read-only split binary and executable test')
    parser.add_argument('--share-restore', action='store_true', help='Share restore across eligible POSIX partitions')
    parser.add_argument('--ordinary-restore', action='store_true', help='Explicitly disable static graph Restore')
    parser.add_argument('--compact-jvm', action='store_true', help='Tune only this batch-mode benchmark JVM')
    parser.add_argument('--compare', type=Path)
    parser.add_argument('--bazel-option', action='append', default=[])
    args = parser.parse_args()
    if sys.platform not in ('darwin', 'linux'):
        parser.error('This native SDK benchmark requires macOS or Linux')
    if args.source_workspace and args.managed_only:
        parser.error('Pass --managed-only during source preparation instead')
    if args.share_restore and (args.ordinary_restore or args.plan in ('plain', 'whole')):
        parser.error('--share-restore requires partitions without an explicit restore override')
    if args.sandbox_inputs and args.plan in ('plain', 'whole'):
        parser.error('--sandbox-inputs requires partitions')
    base = args.directory.resolve()
    base.mkdir(parents=True)
    root = base / 'workspace'
    graph = prepare(root, args.shape, 1024, args.plan, args.restricted, executable=True,
                    ordinary_restore=args.ordinary_restore, sandbox_inputs=args.sandbox_inputs, share_restore=args.share_restore)
    graph['sdk'] = (source_sdk(root, args.source_workspace) if args.source_workspace else
                    archive_sdk(root, args.archive, args.managed_only))
    (base / 'graph.json').write_text(json.dumps(graph, indent=2))
    command = bazel_startup('--batch', '--output_base=' + str(base / 'bazel'))
    if args.compact_jvm:
        command.extend(['--host_jvm_args=-XX:TieredStopAtLevel=1', '--host_jvm_args=-XX:+UseSerialGC',
                        '--host_jvm_args=-Xmx384m'])
    command.extend(['build', '//:grouped', '//:result', '--output_groups=+diagnostics', '--jobs=2', *args.bazel_option])
    if args.native_runfiles:
        (root / 'message.txt').write_text('content')
        with (root / 'BUILD.bazel').open('a') as build:
            build.write('\nload("@rules_msbuild//msbuild:defs.bzl","msbuild_graph_binary","msbuild_graph_test")\n')
            for kind in ['binary', 'test']:
                build.write(f'msbuild_graph_{kind}(name="native_{kind}",graph=":grouped",project="Entry/Entry.csproj",'
                            'native_runfiles=True,data_paths={"message.txt":"data/message.txt"})\n')
                command.append('//:native_' + kind)
    if args.restricted:
        command.append('--extra_execution_platforms=//:restricted')
    for case, expected in cases(SHAPES[args.shape]):
        if case.startswith('Leaf'):
            source = root / case.removesuffix('-api') / 'Code.cs'
            old, new = ('{ public', '{ public const int Added = 42; public') if case.endswith('-api') else ('=> 1', '=> 2')
            text = source.read_text()
            assert old in text
            source.write_text(text.replace(old, new, 1))
        profile = base / (case + '.profile.gz')
        if args.sandbox_inputs:
            original = project_inputs(root, graph)
        elapsed, peak, memory = measure(command + ['--profile=' + str(profile)], root)
        if args.sandbox_inputs:
            assert original == project_inputs(root, graph), f'Build changed checkout inputs: {case}'
        output = root / 'bazel-bin'
        sdk_actions = []
        records = list(actions(profile, output, sdk_actions))
        if case != 'seed':
            assert not sdk_actions, sdk_actions
        if args.sandbox_inputs:
            assert not any(name.startswith('MSBuildGraphContract ') for name in sdk_actions), sdk_actions
            assert all(a['sandboxInputCount'] for a in records), records
            if args.share_restore:
                assert not any(name.startswith('MSBuildSdkDigest ') for name in sdk_actions), sdk_actions
                assert all(a['bazelCacheOnly'] and not a['snapshotRequests'] and not a['snapshotSeconds']
                           and 'sdkHash' not in a['operations'] for a in records), records
        tasks = sum(a['compilerTasks'] for a in records)
        if case == 'seed':
            assert tasks == len(graph['projects']), records
            layouts = [name for name in sdk_actions if name.startswith('SourceSdkLayout ')]
            assert layouts, sdk_actions
            # A retained source workspace owns its own toolchain registrations.
            if args.archive:
                assert len(layouts) == 1, sdk_actions
            if args.source_workspace:
                producer = 'SourceComponentBuild ' if 'components' in graph['sdk'] else 'SourceSdkBuild '
                assert any(name.startswith(producer) for name in sdk_actions), sdk_actions
        elif case == 'noop':
            assert not records, records
        else:
            assert tasks > 0, case
        # This native benchmark explicitly materializes the execution layout.
        sdk, = (root / 'bazel-out').glob('*-exec*/bin/layout')
        layout = output / 'result.layout'
        value = subprocess.check_output([sdk / 'dotnet', layout / 'Entry.dll'], cwd=layout, text=True).strip()
        assert value == f'{expected} 11.0.0', (case, value)
        hashes = {file.name: digest(file) for file in layout.iterdir()}
        assert len(hashes) == 2 * len(graph['projects']) + 2
        if args.native_runfiles:
            if args.archive:
                assert not any(action.startswith('DotnetSdkRuntime ') for action in sdk_actions), sdk_actions
            for target in ['native_binary', 'native_test']:
                runfiles = output / (target + '.runfiles') / '_main'
                if args.archive:
                    host = runfiles / 'layout'
                    assert {item.name for item in host.iterdir()} == {'dotnet', 'host', 'shared'}
                    assert (host / 'dotnet').samefile(sdk / 'dotnet')
                app = runfiles / (target + '.app')
                assert not (output / (target + '.runtime')).exists()
                assert (output / (target + '.app/Leaf0.dll')).is_symlink()
                assert (app / 'data/message.txt').read_text() == 'content'
                assert all((app / name).is_symlink() and digest(app / name) == sha for name, sha in hashes.items())
                assert subprocess.check_output([output / target], cwd=root, text=True).strip() == value
        if args.compare:
            assert hashes == json.loads((args.compare / (case + '.json')).read_text())['hashes'], case
        summary = dict(case=case, seconds=elapsed, maxRssBytes=peak, processTree=memory, tasks=tasks, output=value,
                       sdkBytes=product_bytes([sdk]), graphBytes=product_bytes(output.glob('grouped*.graph')),
                       layoutBytes=product_bytes([layout]), sdkActions=sdk_actions)
        (base / (case + '.json')).write_text(json.dumps(dict(summary, hashes=hashes, actions=records), sort_keys=True))
        print(json.dumps(summary), flush=True)


if __name__ == '__main__':
    main()
