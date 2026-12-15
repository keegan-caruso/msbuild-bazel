"""Create a disposable locked fan-out with a Bazel-produced SDK and local NuGet feed."""

import argparse
import json
from pathlib import Path
import shutil
import subprocess

from partition_benchmark import branch_groups
from publication_fixture import generate
from qualify import DOTNET, ROOT
from sdk_benchmark import archive_sdk


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('root', type=Path)
    parser.add_argument('--archive', type=Path, required=True)
    parser.add_argument('--feed', type=Path, required=True, help='Local feed containing Iced 1.17.0')
    parser.add_argument('--inventory', type=Path, required=True, help='Matching Bazel nuget.lock.json')
    parser.add_argument('--width', type=int, default=8)
    parser.add_argument('--edit-group', choices=['branch', 'leaf', 'pair'], default='branch',
                        help='Keep Leaf1 with its branch, alone, or with its consumer Middle0')
    parser.add_argument('--static-restore', action='store_true', help='Use NuGet static graph evaluation during Sync and Restore')
    sdk = parser.add_mutually_exclusive_group()
    sdk.add_argument('--core-sdk', action='store_true')
    sdk.add_argument('--lean-sdk', action='store_true', help='English-only macOS console layout')
    parser.add_argument('--infer-references', action='store_true')
    parser.add_argument('--pairs', type=int, default=1, help='Number of distinct staged and direct targets')
    args = parser.parse_args()
    if args.pairs < 1:
        parser.error('Expected at least one target pair')
    root = args.root.resolve()
    if args.width < 2 or not args.feed.is_dir():
        parser.error('Expected a local feed and a width of at least two')
    generate(root, args.width, 64, ROOT)
    build = root / 'BUILD.bazel'
    build.write_text('')
    archive_sdk(root, args.archive, True, core_only=args.core_sdk or args.lean_sdk, lean=args.lean_sdk)
    shutil.copyfile(args.inventory, root / 'nuget.lock.json')
    with (root / 'MODULE.bazel').open('a') as module:
        module.write('nuget = use_extension("@rules_msbuild//msbuild:nuget.bzl", "nuget")\n'
                     'nuget.lock(name="nuget", lockfile="//:nuget.lock.json")\nuse_repo(nuget,"nuget")\n')
    leaf = root / 'Leaf1/Leaf1.csproj'
    leaf.write_text(leaf.read_text().replace('</ItemGroup>',
                    '<PackageReference Include="Iced" Version="1.17.0"/></ItemGroup>'))
    with (root / 'Leaf1/Code.cs').open('a') as source:
        source.write('public class UsePackage {public static System.Type Data => typeof(Iced.Intel.Decoder);}\n')
    entry = root / 'Entry/Entry.csproj'
    entry.write_text(entry.read_text().replace('<PropertyGroup>',
                     '<PropertyGroup><OutputType>Exe</OutputType><UseAppHost>false</UseAppHost>'))
    (root / 'Entry/Program.cs').write_text('System.Console.WriteLine(Entry.Value());\n')
    subprocess.run([DOTNET, 'restore', 'Entry/Entry.csproj', '--source', args.feed.resolve(), '--packages',
                    root / '.cache/packages', '--use-lock-file', '-m:1', '-p:NuGetAudit=false'], cwd=root, check=True)
    for folder in root.glob('*/obj'):
        shutil.rmtree(folder)
    properties = {'DisableTransitiveProjectReferences': 'true', 'EnableSourceControlManagerQueries': 'false'}
    if args.static_restore:
        properties['RestoreUseStaticGraphEvaluation'] = 'true'
    (root / 'mappings.json').write_text(json.dumps({'projectDefaults': {'referenceBoundary': True,
        'properties': properties}}))
    with build.open('a') as stream:
        stream.write('''load("@rules_msbuild//msbuild:sync.bzl", "msbuild_sync")
platform(name="restricted", parents=["@platforms//host"], constraint_values=["@rules_msbuild//msbuild:restricted_ipc"])
msbuild_sync(name="sync", projects=["Entry/Entry.csproj"], mappings="mappings.json",
             srcs=glob(["Entry/*","Leaf*/*","Middle*/*","global.json"]), package_lock="@nuget//:packages",
             infer_references=%s)
''' % args.infer_references)
    groups = branch_groups([args.width] * args.width)
    if args.edit_group != 'branch':
        active = ['Leaf1/Leaf1.csproj']
        if args.edit_group == 'pair':
            active.insert(0, 'Middle0/Middle0.csproj')
        # At width two the original branch already is this pair.
        if len(active) < len(groups['branch0']):
            for project in active:
                groups['branch0'].remove(project)
            groups['active'] = active
    with (root / 'targets.bazel').open('w') as stream:
        stream.write('load(":graph.generated.bzl", "app_graph")\n'
                     'app_graph(name="whole", cache_restore=True, profile_build=True, split_outputs=True)\n')
        for pair in range(1, args.pairs + 1):
            suffix = '' if pair == 1 else str(pair)
            for label in ['parts', 'direct']:
                stream.write(f'app_graph(name="{label}{suffix}", cache_restore=True, profile_build=True, '
                             f'sandbox_inputs={label == "direct"}, partitions={json.dumps(groups)})\n')


if __name__ == '__main__':
    main()
