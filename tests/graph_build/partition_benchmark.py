"""Measure complete fan-out layouts and invalidation at four dependency positions."""

import argparse
import gzip
import hashlib
import json
from pathlib import Path
import subprocess
import time

from fixture_host import bazel_environment, bazel_startup
from publication_fixture import generate
from qualify import DOTNET, ROOT, SDK, run

SHAPES = {'17': [3] * 4, '73': [8] * 8, '273': [16] * 16, '1057': [32] * 32,
          'irregular': list(range(31, 0, -2))}
EDITS = ['Entry', 'Middle0', 'Leaf0', 'Leaf1']


def branch_groups(sizes):
    groups = {'entry': ['Entry/Entry.csproj'], 'shared': ['Leaf0/Leaf0.csproj']}
    first = 0
    for i, count in enumerate(sizes):
        groups[f'branch{i}'] = [f'Middle{i}/Middle{i}.csproj'] + [
            f'Leaf{j}/Leaf{j}.csproj' for j in range(first, first + count) if j != 0]
        first += count
    return groups


def prepare(root, shape, kib, plan, restricted, profile=None, *, executable=False, ordinary_restore=False, sandbox_inputs=False, share_restore=False):
    sizes = SHAPES[shape]
    generate(root, len(sizes), kib, ROOT, branch_sizes=sizes)
    if executable:
        project = root / 'Entry/Entry.csproj'
        project.write_text(project.read_text().replace(
            '<PropertyGroup>', '<PropertyGroup><OutputType>Exe</OutputType><UseAppHost>false</UseAppHost>'))
        (root / 'Entry/Program.cs').write_text(
            'System.Console.WriteLine($"{Entry.Value()} {System.Environment.Version}");\n')
    mappings = {'projectDefaults': {'referenceBoundary': True,
                                    'properties': {'DisableTransitiveProjectReferences': 'true'}}}
    if executable:
        # The disposable output base can be inside a rules checkout. Its Git
        # revision is not an input to the synthetic app or its portable PDBs.
        mappings['projectDefaults']['properties']['EnableSourceControlManagerQueries'] = 'false'
    if ordinary_restore:
        mappings['projectDefaults']['properties']['RestoreUseStaticGraphEvaluation'] = 'false'
    if profile:
        mappings['partitioning'] = {'profile': json.loads(profile.read_text())}
    (root / 'mappings.json').write_text(json.dumps(mappings))
    sync = ROOT / 'tools/ProjectSync/bin/Release/net11.0/ProjectSync.dll'
    result = run(DOTNET, sync, root, SDK / 'sdk/11.0.100', 'Entry/Entry.csproj',
                 '--mappings', 'mappings.json', '--partition-report')
    report = next(line.split(' ', 1)[1] for line in result.stdout.splitlines() if line.startswith('PROJECT_SYNC_PARTITIONS '))
    groups = branch_groups(sizes)
    if plan == 'paired':
        for i in range(1, len(sizes), 2):
            groups[f'branch{i - 1}'].extend(groups.pop(f'branch{i}'))
        plan = 'manual'
    options = {'manual': 'partitions=' + json.dumps(groups), 'whole': 'split_outputs=True', 'plain': 'split_outputs=False',
               'auto': 'partitions="auto"'}[plan]
    if share_restore:
        options += ', share_restore=True'
    if sandbox_inputs:
        options += ', sandbox_inputs=True'
    platform = ''
    if restricted:
        with (root / 'MODULE.bazel').open('a') as module:
            module.write('bazel_dep(name="platforms", version="1.0.0")\n')
        platform = ('platform(name="restricted", parents=["@platforms//host"], '
                    'constraint_values=["@rules_msbuild//msbuild:restricted_ipc"])\n')
    (root / 'BUILD.bazel').write_text(
        'load(":graph.generated.bzl", "app_graph")\n'
        'load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_layout")\n'
        f'app_graph(name="grouped", profile_build=True, {options})\n'
        'msbuild_graph_layout(name="result",graph=":grouped",project="Entry/Entry.csproj")\n' + platform)
    graph = json.loads(report)
    owners = {'manual': groups, 'auto': graph['plan']['groups'], 'whole': None, 'plain': None}[plan]
    graph['benchmarkGroups'] = ({'grouped__' + name: paths for name, paths in owners.items()} if owners else
                                {'grouped': [project['path'] for project in graph['projects']]})
    return graph


def actions(profile, output, sdk_actions=None):
    with gzip.open(profile) as stream:
        events = json.load(stream)['traceEvents']
    for event in events:
        if event.get('cat') != 'action processing':
            continue
        if sdk_actions is not None and event['name'].startswith(('SourceSdkLayout ', 'SourceSdkBuild ', 'SourceComponentBuild ', 'MSBuildSdkDigest ', 'DotnetSdkRuntime ', 'MSBuildGraphContract ')):
            sdk_actions.append(event['name'])
        if not event['name'].startswith('MSBuildGraph '):
            continue
        directory = event['name'].split(' ', 1)[1].split('.graph/')[0].rsplit('/', 1)[-1]
        report = json.loads((output / (directory + '.graph/report.json')).read_text())
        yield {'target': directory, 'actionSeconds': event['dur'] / 1e6,
               'operations': {key: value for key, value in (report.get('operations') or {}).items()
                              if key in ('restoreEntry', 'staticGraphRestore', 'batchRestore', 'projectEvaluation',
                                         'externalProjectLoad', 'partitionProjectLoad', 'projectLoad', 'sdkHash')},
               'compilerSeconds': report.get('compilerSeconds'),
               'runnerAllocatedBytes': report.get('runnerAllocatedBytes'),
               'buildNodeEvaluations': report.get('buildNodeEvaluations'),
               'sandboxInputCount': report.get('sandboxInputCount'),
               'bazelCacheOnly': report.get('bazelCacheOnly', False),
               'snapshotSeconds': report['snapshotSeconds'],
               'snapshotRequests': report['hits'] + report['misses'],
               'externalCount': len(report['externalProjects'] or []),
               **{key: report[key] for key in ['compilerTasks', 'restoreSeconds', 'evaluationSeconds', 'executionSeconds']}}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path, help='New disposable directory')
    parser.add_argument('--shape', choices=SHAPES, default='273')
    parser.add_argument('--kib', type=int, default=1024)
    parser.add_argument('--plan', choices=['whole', 'manual', 'auto', 'paired'], default='manual')
    parser.add_argument('--profile', type=Path, help='Versioned partition profile for an automatic plan')
    parser.add_argument('--jobs', type=int, default=2)
    parser.add_argument('--restricted', action='store_true')
    parser.add_argument('--compare', type=Path, help='Earlier run of the same shape for byte comparison')
    args = parser.parse_args()
    if args.kib < 0 or args.jobs < 1:
        parser.error('--kib must be nonnegative and --jobs must be positive')
    if args.profile and args.plan != 'auto':
        parser.error('--profile requires --plan auto')
    base = args.directory.resolve()
    base.mkdir(parents=True)
    root = base / 'workspace'
    graph = prepare(root, args.shape, args.kib, args.plan, args.restricted, args.profile)
    (base / 'graph.json').write_text(json.dumps(graph, indent=2))
    startup = bazel_startup('--batch', '--output_base=' + str(base / 'bazel'))
    command = startup + ['build', '//:grouped', '//:result', '--output_groups=+diagnostics', f'--jobs={args.jobs}']
    if args.restricted:
        command.append('--extra_execution_platforms=//:restricted')
    for case in ['seed', 'noop', *EDITS, *(project + '-api' for project in EDITS)]:
        if case not in ['seed', 'noop']:
            project = case.removesuffix('-api')
            source = root / project / 'Code.cs'
            before = source.read_text()
            after = (before.replace('{ public', '{ public const int Added = 42; public', 1)
                     if case.endswith('-api') else before.replace('=> 1', '=> 2', 1))
            assert after != before
            source.write_text(after)
        profile = base / (case + '.profile.gz')
        start = time.monotonic()
        subprocess.run(command + ['--profile=' + str(profile)], cwd=root, env=bazel_environment(), check=True)
        elapsed = time.monotonic() - start
        output = root / 'bazel-bin'
        records = list(actions(profile, output))
        if case == 'noop':
            assert not records, records
        elif case == 'seed':
            assert sum(item['compilerTasks'] for item in records) == len(graph['projects']), records
        hashes = {f.name: hashlib.sha256(f.read_bytes()).hexdigest() for f in (output / 'result.layout').iterdir()}
        assert len(hashes) == 2 * len(graph['projects']) + 1, case
        if args.compare:
            control = json.loads((args.compare / (case + '.json')).read_text())
            assert hashes == control['hashes'], case
        (base / (case + '.json')).write_text(json.dumps(
            {'seconds': elapsed, 'actions': records, 'hashes': hashes}, sort_keys=True))
        print(case, round(elapsed, 3), 'seconds,', len(records), 'actions,',
              sum(item['compilerTasks'] for item in records), 'compiler tasks', flush=True)


if __name__ == '__main__':
    main()
