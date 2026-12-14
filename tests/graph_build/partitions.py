"""Validate partition ownership and invalidation against a whole SDK graph."""

import json
from pathlib import Path
import subprocess
import tempfile

from external_projects import SYNC, execution_records, fixture, hashes
from fixture_host import bazel_environment, bazel_startup
from qualify import DOTNET, SDK, run


def check(base):
    root = base / 'workspace'
    fixture(root)
    run(DOTNET, SYNC, root, SDK / 'sdk/11.0.100', 'App/App.csproj')
    startup = bazel_startup('--batch', '--output_base=' + str(base / 'bazel'))
    output = root / 'bazel-bin'
    app, left, right, leaf = [f'{name}/{name}.csproj' for name in ['App', 'Left', 'Right', 'Leaf']]
    groups = {'app': [app], 'middle': [left, right], 'shared': [leaf]}

    def declare(parts, options=''):
        (root / 'BUILD.bazel').write_text(
            'load(":graph.generated.bzl", "app_graph")\n'
            'load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_layout", "msbuild_graph_output")\n'
            'app_graph(name="whole", split_outputs=True)\n'
            f'app_graph(name="grouped", partitions={json.dumps(parts)}, {options})\n'
            'msbuild_graph_layout(name="control", graph=":whole", project="App/App.csproj")\n'
            'msbuild_graph_layout(name="delivery", graph=":grouped", project="App/App.csproj")\n'
            'msbuild_graph_output(name="api", graph=":grouped", project="Leaf/Leaf.csproj", artifact="reference")\n')

    def build(name, expected, counts):
        trace = base / (name + '.json')
        subprocess.run(startup + ['build', '//:grouped', '//:whole', '//:delivery', '//:control', '//:api',
                                  '--output_groups=+diagnostics,+workspace', '--execution_log_json_file=' + str(trace)],
                       env=bazel_environment(), cwd=root, check=True)
        for actual, control in [('delivery.layout', 'control.layout'), ('grouped.graph/workspace', 'whole.graph/workspace')]:
            files = hashes(output / actual)
            assert files and files == hashes(output / control), (name, actual)
        assert run(DOTNET, output / 'delivery.layout/App.dll').stdout.strip() == str(expected)
        actual = {}
        for record in execution_records(trace):
            if record['mnemonic'] != 'MSBuildGraph' or record.get('cacheHit'):
                continue
            target = record['listedOutputs'][0].split('.graph/')[0].rsplit('/', 1)[-1]
            if target == 'whole':
                continue
            assert target.startswith('grouped__'), target
            report = json.loads((output / (target + '.graph/report.json')).read_text())
            actual[target.removeprefix('grouped__')] = report['compilerTasks']
        assert actual == counts, (name, actual, counts)
        print('PASS', name, actual, flush=True)

    declare(groups)
    all_groups = {'app': 1, 'middle': 2, 'shared': 1}
    build('seed', 2, all_groups)
    declare({'shared': [leaf], 'middle': [right, left], 'app': [app]})
    build('reordered', 2, {})
    source = root / 'Leaf/Code.cs'
    source.write_text(source.read_text().replace('=> 1', '=> 2'))
    build('leaf', 4, {'shared': 1})
    source.write_text(source.read_text().replace('{ public', '{ public const int NewValue = 42; public'))
    build('api', 4, all_groups)
    # Moving Left into the app group leaves the same runtime and just one local entry.
    declare({'app': [left, app], 'middle': [right], 'shared': [leaf]})
    build('regroup', 4, {'app': 2, 'middle': 1})
    selection = json.loads((output / 'grouped__app.selection.json').read_text())
    assert selection['Entries'] == [app], selection

    for parts, options, message in [
        ({}, '', 'partitions must map'),
        (dict(groups, bad=[]), '', 'nonempty project list'),
        (dict(groups, bad=[app]), '', 'Duplicate partition ownership'),
        (dict(groups, bad=['Absent.csproj']), '', 'Unknown synchronized project'),
        (dict(groups, middle=[left]), '', 'Missing partition ownership'),
        ({'outer': [app, leaf], 'middle': [left, right]}, '', 'Partition cycle'),
        (groups, 'entry_projects=["App/App.csproj"]', 'cannot be combined'),
        (groups, 'target="Pack"', 'require Build'),
    ]:
        declare(parts, options)
        result = subprocess.run(startup + ['build', '//:grouped', '--nobuild'], env=bazel_environment(),
                                cwd=root, text=True, capture_output=True)
        assert result.returncode and message in result.stdout + result.stderr, (message, result.stdout, result.stderr)
        print('PASS', message, flush=True)


if __name__ == '__main__':
    with tempfile.TemporaryDirectory(prefix='explicit-partitions-') as temporary:
        check(Path(temporary).resolve())
