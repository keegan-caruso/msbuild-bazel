"""Validate partition ownership and invalidation against a whole SDK graph."""

import argparse
import json
from pathlib import Path
import subprocess
import sys
import tempfile

from external_projects import SYNC, execution_records, fixture, hashes
from fixture_host import bazel_environment, bazel_startup
from qualify import DOTNET, SDK, run


def check(base, shared=False, reference_inputs=False):
    root = base / 'workspace'
    fixture(root)
    flags = []
    if reference_inputs:
        (root / 'mappings.json').write_text(json.dumps({'projectDefaults': {'properties': {
            'DisableTransitiveProjectReferences': 'true'}}, 'projects': {'App/App.csproj': {
                'referenceBoundary': True, 'compilerReferencesComplete': True,
                'compilerReferences': {f'{p}/{p}.csproj': f'{p}/obj/Release/net11.0/ref/{p}.dll'
                                       for p in ['Left', 'Right']}}}}))
        flags = ['--mappings', 'mappings.json']
        project = root / 'Leaf/Leaf.csproj'
        project.write_text(project.read_text().replace('</PropertyGroup>',
            '<GenerateAssemblyFileVersionAttribute>false</GenerateAssemblyFileVersionAttribute></PropertyGroup>'))
        leaf_source = root / 'Leaf/Code.cs'
        leaf_source.write_text('[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]\n' +
                               leaf_source.read_text() + 'public class Payload {}\n')
    run(DOTNET, SYNC, root, SDK / 'sdk/11.0.100', 'App/App.csproj', *flags)
    startup = bazel_startup('--batch', '--output_base=' + str(base / 'bazel'))
    output = root / 'bazel-bin'
    app, left, right, leaf = [f'{name}/{name}.csproj' for name in ['App', 'Left', 'Right', 'Leaf']]
    groups = {'app': [app], 'middle': [left, right], 'shared': [leaf]}

    def declare(parts, options=''):
        if shared:
            options = 'share_restore=True, linux_stable_paths=False, ' + options
        (root / 'BUILD.bazel').write_text(
            'load(":graph.generated.bzl", "app_graph")\n'
            'load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_layout", "msbuild_graph_output")\n'
            'app_graph(name="whole", split_outputs=True)\n'
            f'app_graph(name="grouped", partitions={json.dumps(parts)}, profile_build=True, {options})\n'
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
        restores = 0
        digest_actions = 0
        for record in execution_records(trace):
            if record['mnemonic'] == 'MSBuildGraphRestore' and not record.get('cacheHit'):
                restores += 1
                assert not any(item['path'].endswith('.cs') for item in record['inputs'])
            if record['mnemonic'] == 'MSBuildSdkDigest' and not record.get('cacheHit'):
                digest_actions += 1
            if record['mnemonic'] != 'MSBuildGraph' or record.get('cacheHit'):
                continue
            target = record['listedOutputs'][0].split('.graph/')[0].rsplit('/', 1)[-1]
            report = json.loads((output / (target + '.graph/report.json')).read_text())
            if target == 'whole':
                continue
            assert target.startswith('grouped__'), target
            assert 'sdkHash' not in report['operations'], report
            assert report['partitionRestore'] == shared
            assert report['runnerAllocatedBytes'] > 0, report
            if report['compilerTasks']:
                assert report['compilerSeconds'] > 0, report
            if shared and target == 'grouped__shared':
                assets = [item['path'] for item in record['inputs'] if '_partition_restore.restore/' in item['path']]
                assert assets and all('/Leaf/obj/' in path for path in assets), assets
            if shared:
                assert report['evaluatedProjects'] == report['compilerTasks'], report
                assert report['ownedOnly'] == bool(report['externalProjects']), report
            if reference_inputs and target == 'grouped__app':
                inputs = [item['path'] for item in record['inputs'] if 'grouped__middle.graph/' in item['path']]
                assert any('/references/' in path for path in inputs), inputs
                assert all('/references/' in path or '/ref/' in path for path in inputs), inputs
            if not shared and name == 'seed' and target == 'grouped__middle' and sys.platform != 'win32':
                operations = report['operations']
                assert operations['batchRestore']['calls'] == 1 and 'restoreEntry' not in operations
                assert operations['partitionProjectLoad']['calls'] == 2
                assert operations['externalProjectLoad']['calls'] == 1
            actual[target.removeprefix('grouped__')] = report['compilerTasks']
        assert restores == int(shared and name in ('seed', 'definition')), (name, restores)
        assert digest_actions == 0, (name, digest_actions)
        assert actual == counts, (name, actual, counts)
        print('PASS', name, actual, flush=True)

    declare(groups)
    all_groups = {'app': 1, 'middle': 2, 'shared': 1}
    build('seed', 2, all_groups)
    if reference_inputs:
        leaf_source.write_text(leaf_source.read_text().replace('class Payload {}', 'class Payload { public int X; }'))
        build('private-leaf-api', 2, {'shared': 1, 'middle': 2})
        leaf_source.write_text(leaf_source.read_text().replace('1.0.0.0', '2.3.4.5'))
        build('leaf-file-version', 2, all_groups)
        source = root / 'Left/Code.cs'
        original = source.read_text()
        source.write_text(original.replace('{ public', '{ public static Payload Get() => null; public'))
        build('expose-leaf', 2, {'middle': 2, 'app': 1})
        leaf_source.write_text(leaf_source.read_text().replace('int X', 'int Y'))
        build('public-leaf-api', 2, all_groups)
        source.write_text(original)
        build('hide-leaf', 2, {'middle': 2, 'app': 1})
        source.write_text(source.read_text().replace('=> Leaf.Value()', '=> 1 + Leaf.Value()'))
        build('middle-body', 3, {'middle': 2})
        source.write_text(source.read_text().replace('{ public', '{ public const int NewValue = 42; public'))
        build('middle-api', 3, {'middle': 2, 'app': 1})
        # A now-unused private dependency must disappear from the app manifest.
        for name in ('Left', 'Right'):
            source = root / name / 'Code.cs'
            source.write_text(source.read_text().replace('Leaf.Value()', '2'))
        build('removed-dependency', 5, {'middle': 2, 'app': 1})
        # Refresh the authoritative contract without changing upstream definitions.
        entry = root / app
        entry.write_text(entry.read_text().replace('</Project>', '<!-- entry only --></Project>'))
        run(DOTNET, SYNC, root, SDK / 'sdk/11.0.100', app, *flags)
        build('definition', 5, {'app': 1})
        return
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
    selection = json.loads((output / 'grouped__app.contract.json').read_text())
    assert selection['Entries'] == [app], selection

    if shared:
        project = root / leaf
        project.write_text(project.read_text().replace('</Project>', '<!-- definition edit --></Project>'))
        run(DOTNET, SYNC, root, SDK / 'sdk/11.0.100', app)
        build('definition', 4, {'app': 2, 'middle': 1, 'shared': 1})
        return

    for parts, options, message in [
        ({}, '', 'partitions must map'),
        (dict(groups, bad=[]), '', 'nonempty project list'),
        (dict(groups, bad=[app]), '', 'Duplicate partition ownership'),
        (dict(groups, bad=['Absent.csproj']), '', 'Unknown synchronized project'),
        (dict(groups, middle=[left]), '', 'Missing partition ownership'),
        ({'outer': [app, leaf], 'middle': [left, right]}, '', 'cycle in dependency graph'),
        (groups, 'entry_projects=["App/App.csproj"]', 'cannot be combined'),
        (groups, 'target="Pack"', 'require Build'),
    ]:
        declare(parts, options)
        result = subprocess.run(startup + ['build', '//:grouped', '--nobuild'], env=bazel_environment(),
                                cwd=root, text=True, capture_output=True)
        assert result.returncode and message in result.stdout + result.stderr, (message, result.stdout, result.stderr)
        print('PASS', message, flush=True)


def check_restore(base):
    # Both consumers have one entry and external references. Only the app's
    # 32-project closure qualifies for static Restore. Left sees 30 projects.
    root = base / 'restore'
    fixture(root)
    leaf = root / 'Leaf/Leaf.csproj'
    libraries = []
    for i in range(28):
        project = root / f'Lib{i}/Lib{i}.csproj'
        project.parent.mkdir()
        project.write_text(leaf.read_text())
        libraries.append(project.relative_to(root).as_posix())
    references = ''.join(f'<ProjectReference Include="../{path}" />' for path in libraries)
    leaf.write_text(leaf.read_text().replace('</ItemGroup>', references + '</ItemGroup>'))
    run(DOTNET, SYNC, root, SDK / 'sdk/11.0.100', 'App/App.csproj')
    groups = {'libs': ['Leaf/Leaf.csproj', *libraries], 'left': ['Left/Left.csproj'],
              'app': ['App/App.csproj', 'Right/Right.csproj']}
    (root / 'BUILD.bazel').write_text(
        'load(":graph.generated.bzl", "app_graph")\n'
        'load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_layout")\n'
        'app_graph(name="whole", split_outputs=True)\n'
        f'app_graph(name="grouped", partitions={json.dumps(groups)}, profile_build=True)\n'
        'msbuild_graph_layout(name="control", graph=":whole", project="App/App.csproj")\n'
        'msbuild_graph_layout(name="delivery", graph=":grouped", project="App/App.csproj")\n')
    startup = bazel_startup('--batch', '--output_base=' + str(base / 'restore-bazel'))
    subprocess.run(startup + ['build', '//:grouped', '//:control', '//:delivery', '--output_groups=+diagnostics'],
                   env=bazel_environment(), cwd=root, check=True)
    output = root / 'bazel-bin'
    app = json.loads((output / 'grouped__app.graph/report.json').read_text())
    left = json.loads((output / 'grouped__left.graph/report.json').read_text())
    assert app['operations']['staticGraphRestore']['calls'] == 1
    assert app['operations']['externalProjectLoad']['calls'] == len(groups['libs']) + len(groups['left'])
    assert app['compilerTasks'] == len(groups['app'])
    assert left['operations']['restoreEntry']['calls'] == 1
    assert left['operations']['externalProjectLoad']['calls'] == len(groups['libs'])
    assert hashes(output / 'delivery.layout') == hashes(output / 'control.layout')
    assert run(DOTNET, output / 'delivery.layout/App.dll').stdout.strip() == '2'
    print('PASS partition Restore and external project evaluation', flush=True)


def check_deep(base):
    # Verify three-level transitive pruning (App -> Outer -> Inner -> Leaf):
    # private API edits at depth 2 or 3 skip App, while FileVersion bumps,
    # transitive public exposure, or removed calls still invalidate App.
    root = base / 'deep'
    fixture(root)
    for obsolete in ('Left', 'Right'):
        for child in sorted((root / obsolete).rglob('*'), reverse=True):
            child.unlink()
        (root / obsolete).rmdir()
    for name, deps in [('Leaf', []), ('Inner', ['Leaf']), ('Outer', ['Inner']), ('App', ['Outer'])]:
        folder = root / name
        folder.mkdir(exist_ok=True)
        refs = ''.join(f'<ProjectReference Include="../{dep}/{dep}.csproj" />' for dep in deps)
        kind = 'Exe' if name == 'App' else 'Library'
        extra = '<GenerateAssemblyFileVersionAttribute>false</GenerateAssemblyFileVersionAttribute>' if name == 'Leaf' else ''
        (folder / f'{name}.csproj').write_text(
            f'<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>'
            f'<OutputType>{kind}</OutputType>{extra}</PropertyGroup><ItemGroup>{refs}</ItemGroup></Project>')
    (root / 'Leaf/Code.cs').write_text(
        '[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]\n'
        'public static class Leaf { public static int Value() => 1; }\n'
        'public class Payload {}\n')
    (root / 'Inner/Code.cs').write_text(
        'public static class Inner { public static int Value() => Leaf.Value(); }\n'
        'public class InnerPayload {}\n')
    (root / 'Outer/Code.cs').write_text(
        'public static class Outer { public static int Value() => Inner.Value(); }\n')
    (root / 'App/Code.cs').write_text('System.Console.WriteLine(Outer.Value());\n')
    (root / 'mappings.json').write_text(json.dumps({
        'projectDefaults': {'properties': {'DisableTransitiveProjectReferences': 'true'}},
        'projects': {
            'Outer/Outer.csproj': {
                'referenceBoundary': True,
                'compilerReferencesComplete': True,
                'compilerReferences': {'Inner/Inner.csproj': 'Inner/obj/Release/net11.0/ref/Inner.dll'},
            },
            'App/App.csproj': {
                'referenceBoundary': True,
                'compilerReferencesComplete': True,
                'compilerReferences': {'Outer/Outer.csproj': 'Outer/obj/Release/net11.0/ref/Outer.dll'},
            },
        },
    }))
    run(DOTNET, SYNC, root, SDK / 'sdk/11.0.100', 'App/App.csproj', '--mappings', 'mappings.json')
    groups = {
        'app': ['App/App.csproj'],
        'outer': ['Outer/Outer.csproj'],
        'inner': ['Inner/Inner.csproj'],
        'leaf': ['Leaf/Leaf.csproj'],
    }
    (root / 'BUILD.bazel').write_text(
        'load(":graph.generated.bzl", "app_graph")\n'
        'load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_layout")\n'
        'app_graph(name="whole", split_outputs=True)\n'
        f'app_graph(name="grouped", partitions={json.dumps(groups)}, share_restore=True, linux_stable_paths=False, profile_build=True)\n'
        'msbuild_graph_layout(name="control", graph=":whole", project="App/App.csproj")\n'
        'msbuild_graph_layout(name="delivery", graph=":grouped", project="App/App.csproj")\n')
    startup = bazel_startup('--batch', '--output_base=' + str(base / 'deep-bazel'))
    output = root / 'bazel-bin'

    def build(name, expected, counts):
        trace = base / ('deep-' + name + '.json')
        subprocess.run(startup + ['build', '//:grouped', '//:whole', '//:delivery', '//:control',
                                  '--output_groups=+diagnostics,+workspace', '--execution_log_json_file=' + str(trace)],
                       env=bazel_environment(), cwd=root, check=True)
        for actual_dir, control_dir in [('delivery.layout', 'control.layout'), ('grouped.graph/workspace', 'whole.graph/workspace')]:
            files = hashes(output / actual_dir)
            assert files and files == hashes(output / control_dir), (name, actual_dir)
        assert run(DOTNET, output / 'delivery.layout/App.dll').stdout.strip() == str(expected)
        actual = {}
        for record in execution_records(trace):
            if record['mnemonic'] != 'MSBuildGraph' or record.get('cacheHit'):
                continue
            target = record['listedOutputs'][0].split('.graph/')[0].rsplit('/', 1)[-1]
            if target == 'whole':
                continue
            if target == 'grouped__app':
                inputs = [item['path'] for item in record['inputs']
                          if any(f'grouped__{p}.graph/' in item['path'] for p in ('outer', 'inner', 'leaf'))]
                assert any('grouped__outer.graph/references/' in p for p in inputs), inputs
                assert any('grouped__inner.graph/references/' in p for p in inputs), inputs
                assert all('/references/' in p or '/ref/' in p for p in inputs), inputs
            report = json.loads((output / (target + '.graph/report.json')).read_text())
            actual[target.removeprefix('grouped__')] = report['compilerTasks']
        assert actual == counts, (name, actual, counts)
        print('PASS deep', name, actual, flush=True)

    leaf_cs = root / 'Leaf/Code.cs'
    inner_cs = root / 'Inner/Code.cs'
    outer_cs = root / 'Outer/Code.cs'
    build('seed', 1, {'app': 1, 'outer': 1, 'inner': 1, 'leaf': 1})
    # Private Leaf API edit skips both Outer and App.
    leaf_cs.write_text(leaf_cs.read_text().replace('class Payload {}', 'class Payload { public int X; }'))
    build('private-leaf-api', 1, {'leaf': 1, 'inner': 1})
    # Private Inner API edit skips App.
    inner_cs.write_text(inner_cs.read_text().replace('class InnerPayload {}', 'class InnerPayload { public int Z; }'))
    build('private-inner-api', 1, {'inner': 1, 'outer': 1})
    # Leaf FileVersion bump changes Inner's references manifest, rebuilding Outer and App.
    leaf_cs.write_text(leaf_cs.read_text().replace('1.0.0.0', '2.3.4.5'))
    build('leaf-file-version', 1, {'leaf': 1, 'inner': 1, 'outer': 1, 'app': 1})
    # Expose Inner through Outer and Leaf through Inner; subsequent Leaf API edit rebuilds App.
    inner_cs.write_text(inner_cs.read_text().replace('{ public', '{ public static Payload GetLeaf() => null; public'))
    outer_cs.write_text(outer_cs.read_text().replace('{ public', '{ public static InnerPayload GetInner() => null; public'))
    build('expose-transitive', 1, {'inner': 1, 'outer': 1, 'app': 1})
    leaf_cs.write_text(leaf_cs.read_text().replace('int X', 'int Y'))
    build('exposed-leaf-api', 1, {'leaf': 1, 'inner': 1, 'outer': 1, 'app': 1})
    # Removing Inner's call to Leaf removes Leaf from App's deps.json.
    inner_cs.write_text('public static class Inner { public static int Value() => 7; }\npublic class InnerPayload { public int Z; }\n')
    build('removed-leaf', 7, {'inner': 1, 'outer': 1, 'app': 1})


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--shared', action='store_true')
    parser.add_argument('--reference-inputs', action='store_true')
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix='explicit-partitions-') as temporary:
        check(Path(temporary).resolve(), args.shared or args.reference_inputs, args.reference_inputs)
        if args.reference_inputs:
            check_deep(Path(temporary).resolve())
        elif not args.shared:
            check_restore(Path(temporary).resolve())
