"""Qualify downloaded SDK + native NuGet update + offline sync on runtime sources.

Keep the full source for update checks and a closed, relocatable consumer workspace.
Use runtime_qualify, runtime_benchmark and runtime_complete_remote for execution.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tarfile
import tempfile
import time

from runtime_prepare import COMMIT, SOURCE_SHA256
from runtime_feed_config import pin_runtime_feeds
from runtime_source_compatibility import LINKER_DRIVER, compatible_source
from runtime_sync_inputs import SYNC_SRCS, assert_preparation_reused

ROOT = Path(__file__).resolve().parents[3]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('source_archive', type=Path)
    parser.add_argument('output', type=Path, help='fresh owned preparation directory')
    parser.add_argument('--architecture', choices=['arm64', 'x64'], default='arm64')
    parser.add_argument('--slice', choices=['loaded-common', 'runtime-suites', 'runtime-product'], default='loaded-common', help='four roots, the reviewed test graph, or the complete shared-framework developer product')
    parser.add_argument('--evaluation-reuse', action='store_true', help='opt into the reviewed Pipelines body/API evaluation contract')
    parser.add_argument('--qualification-cache', action='store_true', help='reuse qualified projects through RULES_MSBUILD_PROJECT_CACHE_URL')
    parser.add_argument('--evaluation-cache-mb', type=int, default=512, help='explicit retained-evaluation memory budget; 1024 for the large reviewed graph')
    parser.add_argument('--distdir', type=Path, help='export verified NuGet archives for Bazel acquisition and the offline product inventory')
    parser.add_argument('--nuget-http-cache', type=Path, help='explicit native NuGet acquisition cache for update/check')
    parser.add_argument('--sdk-archive', type=Path, help='recipe containing immutable SDK archive facts instead of release-metadata resolution')
    parser.add_argument('--resume', action='store_true', help='recheck a retained preparation after a completed sync; consumer workspace must still be absent')
    args = parser.parse_args()
    if args.evaluation_cache_mb <= 0:
        parser.error('--evaluation-cache-mb must be positive')
    if args.qualification_cache and not os.environ.get('RULES_MSBUILD_PROJECT_CACHE_URL'):
        parser.error('--qualification-cache requires RULES_MSBUILD_PROJECT_CACHE_URL')
    qualification = 'qualification_cache=True,' if args.qualification_cache else ''
    product = args.slice == 'runtime-product'
    if product:
        entries = ['src/libraries/sfx-src.proj']
        frameworks = {entries[0]: 'net10.0-linux'}
        edit = None
    else:
        descriptor = 'runtime_source_host_edit.json' if args.slice == 'runtime-suites' else 'runtime_loaded_common_edit.json'
        edit = json.loads(Path(__file__).with_name(descriptor).read_text())
        entries = edit['entries']
        selection = json.loads((ROOT / 'tests/runtime/subset_slices.json').read_text())
        assert selection['commit'] == COMMIT
        frameworks = {}
        for row in selection['slices']:
            for value in row['entries']:
                project = value if isinstance(value, str) else value['project']
                framework = row['framework'] if isinstance(value, str) else value['framework']
                if project in entries:
                    assert project not in frameworks or frameworks[project] == framework, project
                    frameworks[project] = framework
        assert set(frameworks) == set(entries)
    assert os.uname().sysname == 'Linux' and os.uname().machine == {'arm64': 'aarch64', 'x64': 'x86_64'}[args.architecture]
    assert hashlib.sha256(args.source_archive.read_bytes()).hexdigest() == SOURCE_SHA256
    base = args.output.resolve()
    source = base / 'source'
    if args.resume:
        assert source.is_dir() and not (base / 'workspace').exists()
        assert (source / 'nuget.lock.json').is_file()
        # Locks and Bazel declarations are owned preparation products. Every
        # authored upstream file must match the pinned archive plus reviewed adaptations.
        with tarfile.open(args.source_archive) as archive:
            prefix = 'runtime-' + COMMIT + '/'
            for member in archive:
                if not (member.isfile() or member.issym()):
                    continue
                relative = member.name.removeprefix(prefix)
                if Path(relative).name.startswith('packages.') and relative.endswith('.lock.json'):
                    continue
                expected = compatible_source(relative, archive.extractfile(member).read())
                if relative == 'NuGet.config':
                    with tempfile.TemporaryDirectory() as directory:
                        config = Path(directory)/'NuGet.config'
                        config.write_bytes(expected)
                        pin_runtime_feeds(config, packages=('Microsoft.TestPlatform.ObjectModel',))
                        expected = config.read_bytes()
                assert not (source/relative).is_symlink() and (source/relative).read_bytes() == expected, relative
    else:
        base.mkdir(parents=True, exist_ok=False)
        with tarfile.open(args.source_archive) as archive:
            archive.extractall(base, filter='data')
        (base / ('runtime-' + COMMIT)).rename(source)
        # The upstream README link is irrelevant to compilation. Materialize safe
        # authored links in this owned copy so the updater can reject all symlinks.
        for path in source.rglob('*'):
            if path.is_symlink():
                target = path.resolve()
                assert target.is_relative_to(source) and target.is_file()
                data = target.read_bytes()
                path.unlink()
                path.write_bytes(data)
        linker = source / LINKER_DRIVER
        linker.write_bytes(compatible_source(LINKER_DRIVER, linker.read_bytes()))
    # Avoid differently signed copies of the same package racing across feeds.
    pin_runtime_feeds(source / 'NuGet.config', packages=('Microsoft.TestPlatform.ObjectModel',))
    subprocess.run(['python3', str(Path(__file__).with_name('runtime_contract.py')), str(source / 'mappings.json'),
                    '--platform', 'linux-' + args.architecture, '--prepared-restore', '--resolve-references']
                    + (['--restore-reuse'] if args.qualification_cache else [])
                    + (['--evaluation-reuse'] if args.evaluation_reuse else []), check=True)
    mapping_path = source / 'mappings.json'
    mapping = json.loads(mapping_path.read_text())
    overrides = {project: {'TargetFramework': framework} for project, framework in frameworks.items() if framework != 'net10.0'}
    if overrides:
        mapping['entryProperties'] = overrides
        mapping_path.write_text(json.dumps(mapping, indent=2) + '\n')
    module = ('module(name="runtime_downloaded_workflow")\nbazel_dep(name="rules_msbuild",version="0.0.0")\n'
              'local_path_override(module_name="rules_msbuild",path=' + json.dumps(str(ROOT)) + ')\n'
              'dotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")\n'
              'dotnet.sdk(name="dotnet",version="11.0.100")\nuse_repo(dotnet,"dotnet")\nregister_toolchains("@dotnet//:all")\n')
    if args.sdk_archive:
        facts = json.loads(args.sdk_archive.read_text())['sdk']
        assert facts['version'] == '11.0.100' and facts['platform'] == 'linux-' + args.architecture
        attributes = ','.join(key + '=' + json.dumps(value) for key, value in facts.items())
        module = module.replace('dotnet.sdk(name="dotnet",version="11.0.100")', 'dotnet.sdk_archive(name="dotnet",' + attributes + ')')
    inventory = ('nuget=use_extension("@rules_msbuild//msbuild:nuget.bzl","nuget")\n'
                 'nuget.lock(name="nuget",lockfile="//:nuget.lock.json")\nuse_repo(nuget,"nuget")\n')
    update = ('load("@rules_msbuild//msbuild:sync.bzl","msbuild_nuget_update","msbuild_sync")\n'
              'entries=' + json.dumps(entries) + '\n'
              'msbuild_nuget_update(name="update_packages",projects=entries,framework="net10.0",mappings="mappings.json")\n')
    sync = 'msbuild_sync(name="sync",projects=entries,framework="net10.0",mappings="mappings.json",package_lock="@nuget//:packages",package_build=True,resolve_references=True,' + qualification + SYNC_SRCS + ')\n'
    if args.resume:
        assert (source / 'MODULE.bazel').read_text() in [module, module + inventory]
        assert (source / 'BUILD.bazel').read_text().startswith(update)
    (source / 'MODULE.bazel').write_text(module)
    (source / 'BUILD.bazel').write_text(update)
    command = [str(ROOT / 'scripts/bazel-launcher.sh'), '--output_base=' + str(base / 'sync-bazel'), 'run']
    options = ['--repository_cache=' + os.environ['RULES_MSBUILD_TEST_REPOSITORY_CACHE']] if os.environ.get('RULES_MSBUILD_TEST_REPOSITORY_CACHE') else []
    rows = []

    def run(label, target, check=False):
        start = time.monotonic()
        trace = base / (label + '.actions.json')
        with (base / (label + '.log')).open('w') as log:
            extra = ['--check'] if check else []
            if target == '//:update_packages':
                if args.nuget_http_cache:
                    extra += ['--http-cache', str(args.nuget_http_cache.resolve())]
                if args.distdir:
                    extra += ['--distdir', str(args.distdir.resolve())]
            subprocess.run(command + [target, *options, '--execution_log_json_file=' + str(trace)] + (['--', *extra] if extra else []), cwd=source,
                           stdout=log, stderr=subprocess.STDOUT, check=True)
        elapsed = time.monotonic() - start
        if label == 'sync-check':
            assert_preparation_reused(trace)
        rows.append(dict(command=target + (' -- --check' if check else ''), seconds=elapsed))
        print(json.dumps(rows[-1]), flush=True)

    try:
        if not args.resume:
            run('update', '//:update_packages')
        run('update-check', '//:update_packages', True)
        (source / 'MODULE.bazel').write_text(module + inventory)
        (source / 'BUILD.bazel').write_text(update + sync)
        if product:
            if not args.distdir:
                raise ValueError('The full product requires --distdir for offline native framework selection')
            from runtime_product_inventory import inventory as product_inventory, configure_sync
            build_mapping = source/'sync-mappings.json'
            shutil.copyfile(mapping_path, build_mapping)
            product_inventory(source, args.distdir.resolve(),
                Path(os.environ.get('RULES_MSBUILD_DOTNET_ROOT', ROOT/'.tools/dotnet')).resolve(),
                base/'runtime-product.json', build_mapping, base, architecture=args.architecture)
            entries, overrides = configure_sync(base/'runtime-product.json', build_mapping)
            sync = 'msbuild_sync(name="sync",projects=' + json.dumps(entries) + ',mappings="sync-mappings.json",package_lock="@nuget//:packages",package_build=True,resolve_references=True,' + qualification + SYNC_SRCS + ')\n'
            (source/'BUILD.bazel').write_text(update + sync)
        run('sync', '//:sync')
        run('sync-check', '//:sync', True)
        contract = json.loads((source / 'graph.generated.json').read_text())
        variants = [v for p in contract['Projects'].values() for v in p.get('Configurations') or [p]]
        assert contract['Entries'] == entries
        compilations = sum(bool(v['OutputDirectories'] or v.get('OutputFiles')) for v in variants)
        if edit:
            assert compilations == edit['compiled'], 'Unexpected reviewed compilation scope'
        assert contract.get('EntryProperties', {}) == overrides
        paths = set(contract['SharedInputs']) | set(contract['DefinitionDigests']) | {p for v in variants for p in v['Inputs']}
        paths |= set(contract['Restore']['Inputs'])
        workspace = base / 'workspace'
        workspace.mkdir()
        for path in sorted(paths):
            original = source / path
            assert original.resolve().is_relative_to(source) and original.is_file(), path
            destination = workspace / path
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(original, destination)
        for name in ['graph.generated.json', 'graph.generated.bzl', 'nuget.lock.json', 'mappings.json', 'NuGet.config']:
            shutil.copyfile(source / name, workspace / name)
        if product:
            shutil.copyfile(base/'runtime-product.json', workspace/'runtime-product.json')
            shutil.copyfile(source/'sync-mappings.json', workspace/'sync-mappings.json')
            for name in ['LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT']:
                shutil.copyfile(source / name, workspace / name)
        (workspace / 'MODULE.bazel').write_text(module + inventory)
        # Update belongs in the retained full source, not this pruned consumer.
        budget = ',evaluation_cache_mb=' + str(args.evaluation_cache_mb) if args.evaluation_cache_mb != 512 else ''
        (workspace / 'BUILD.bazel').write_text('alias(name="packages",actual="@nuget//:packages")\nload(":graph.generated.bzl","app_graph")\napp_graph(name="graph",linux_stable_paths=True,linux_worker=True,retain_intermediates=True' + budget + ')\n'
            'load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph_output")\n'
            'msbuild_graph_output(name="pipelines_assembly",graph=":graph",path="artifacts/bin/System.IO.Pipelines/Release/net10.0/System.IO.Pipelines.dll",visibility=["//visibility:public"])\n')
        manifest = json.loads((source / 'nuget.lock.json').read_text())
        query = [str(ROOT / 'scripts/bazel-launcher.sh'), '--output_base=' + str(base / 'sync-bazel')]
        execution_root = Path(subprocess.check_output(query + ['info', 'execution_root'], cwd=source, text=True).strip())
        archives = subprocess.check_output(query + ['cquery', '@nuget//:archives', '--output=files'], cwd=source, text=True).splitlines()
        feed = workspace / '.package-source'
        feed.mkdir()
        expected = {p['id'].lower() + '.' + p['version'].lower() + '.nupkg': p['sha256'] for p in manifest['packages']}
        assert {Path(path).name for path in archives} == expected.keys()
        for path in archives:
            archive = execution_root / path
            assert hashlib.sha256(archive.read_bytes()).hexdigest() == expected[archive.name]
            shutil.copyfile(archive, feed / archive.name)
        shutil.copyfile(source / 'MODULE.bazel.lock', workspace / 'MODULE.bazel.lock')
        summary = dict(resumed=args.resume, qualificationCache=args.qualification_cache, restoreReuseInputs=mapping.get('restoreReuseInputs'), evaluationReuseInputs=contract.get('EvaluationReuseInputs'), evaluationCacheMiB=args.evaluation_cache_mb, commit=COMMIT, sourceSha256=SOURCE_SHA256, sdk='11.0.100', slice=args.slice, entries=entries,
                       configurations=len(variants), compilations=compilations,
                       archives=len(manifest['packages']), nativeLocks=len(manifest['lockFiles']), inputs=len(paths), commands=rows)
        (base / 'summary.json').write_text(json.dumps(summary, indent=2) + '\n')
        print(json.dumps(summary), flush=True)
    finally:
        subprocess.run([str(ROOT / 'scripts/bazel-launcher.sh'), '--output_base=' + str(base / 'sync-bazel'), 'shutdown'],
                       cwd=source, check=False, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


if __name__ == '__main__':
    main()
