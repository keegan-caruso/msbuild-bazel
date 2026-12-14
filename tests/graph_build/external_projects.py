"""Exercise the external project boundary with real SDK builds and Bazel actions."""

import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile

from fixture_host import bazel_environment, bazel_startup, sdk_declaration
from qualify import DOTNET, ROOT, SDK, run

SYNC = ROOT / 'tools/ProjectSync/bin/Release/net11.0/ProjectSync.dll'


def fixture(root):
    root.mkdir()
    shutil.copy(ROOT / 'global.json', root)
    (root / 'MODULE.bazel').write_text(
        'module(name="external_projects")\n'
        'bazel_dep(name="rules_msbuild",version="0.0.0")\n'
        f'local_path_override(module_name="rules_msbuild",path={json.dumps(ROOT.as_posix())})\n'
        'dotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")\n'
        + sdk_declaration(global_json='//:global.json')
        + 'use_repo(dotnet,"dotnet")\nregister_toolchains("@dotnet//:all")\n')
    for name, deps in [('Leaf', []), ('Left', ['Leaf']), ('Right', ['Leaf']), ('App', ['Left', 'Right'])]:
        folder = root / name
        folder.mkdir()
        refs = ''.join(f'<ProjectReference Include="../{dep}/{dep}.csproj" />' for dep in deps)
        kind = 'Exe' if name == 'App' else 'Library'
        (folder / f'{name}.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>'
            f'<OutputType>{kind}</OutputType></PropertyGroup><ItemGroup>{refs}</ItemGroup></Project>')
        expression = ' + '.join(f'{dep}.Value()' for dep in deps) or '1'
        (folder / 'Code.cs').write_text(f'System.Console.WriteLine({expression});' if name == 'App' else
                                        f'public static class {name} {{ public static int Value() => {expression}; }}')
    (root / 'BUILD.bazel').write_text(
        'load(":graph.generated.bzl", "app_graph")\n'
        'load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_layout")\n'
        'app_graph(name="whole", split_outputs=True)\n'
        'app_graph(name="leaf", split_outputs=True, entry_projects=["Leaf/Leaf.csproj"])\n'
        'app_graph(name="left", split_outputs=True, entry_projects=["Left/Left.csproj"], external_projects=[":leaf"])\n'
        'app_graph(name="right", split_outputs=True, entry_projects=["Right/Right.csproj"], external_projects=[":leaf"])\n'
        'app_graph(name="top", split_outputs=True, entry_projects=["App/App.csproj"], external_projects=[":left",":right"])\n'
        'msbuild_graph_layout(name="control", graph=":whole", project="App/App.csproj")\n'
        'msbuild_graph_layout(name="delivery", graph=":top", project="App/App.csproj")\n')


def hashes(directory):
    return {file.relative_to(directory): hashlib.sha256(file.read_bytes()).digest()
            for file in directory.rglob('*') if file.is_file()}


def execution_records(trace):
    text = trace.read_text().lstrip()
    decoder = json.JSONDecoder()
    while text:
        record, end = decoder.raw_decode(text)
        yield record
        text = text[end:].lstrip()


def check(base):
    root = base / 'workspace'
    fixture(root)
    startup = bazel_startup('--batch', '--output_base=' + str(base / 'bazel'))
    output = root / 'bazel-bin'
    leaf = root / 'Leaf/Code.cs'
    project = root / 'Leaf/Leaf.csproj'

    def sync(disable_transitive=False):
        properties = {'DisableTransitiveProjectReferences': 'true'} if disable_transitive else {}
        (root / 'mappings.json').write_text(json.dumps({'projectDefaults': {'properties': properties}}))
        run(DOTNET, SYNC, root, SDK / 'sdk/11.0.100', 'App/App.csproj', '--mappings', 'mappings.json')

    def build(name, expected, changed):
        trace = base / (name + '.json')
        subprocess.run(startup + ['build', '//:leaf', '//:left', '//:right', '//:top', '//:delivery', '//:control',
                                  '--output_groups=+diagnostics', '--execution_log_json_file=' + str(trace)],
                       env=bazel_environment(), cwd=root, check=True)
        assert hashes(output / 'control.layout') == hashes(output / 'delivery.layout'), name
        assert run(DOTNET, output / 'delivery.layout/App.dll').stdout.strip() == str(expected)
        actions = set()
        for record in execution_records(trace):
            if record['mnemonic'] != 'MSBuildGraph' or record.get('cacheHit'):
                continue
            graph = record['listedOutputs'][0].split('.graph/')[0].rsplit('/', 1)[-1]
            if graph == 'whole':
                continue
            actions.add(graph)
            if graph != 'leaf':
                report = json.loads((output / (graph + '.graph/report.json')).read_text())
                assert report['compilerTasks'] == 1 and report['misses'] == 1, report
                assert not any(item['path'].endswith('Leaf/Code.cs') for item in record['inputs'])
        assert actions == changed, (name, actions, changed)
        print('PASS', name, sorted(actions), flush=True)

    all_graphs = {'leaf', 'left', 'right', 'top'}
    sync()
    original = leaf.read_text()
    build('seed', 2, all_graphs)
    leaf.write_text(original.replace('=> 1', '=> 2'))
    build('body', 4, {'leaf'})
    leaf.write_text(leaf.read_text().replace('{ public', '{ public const int NewValue = 42; public'))
    build('api', 4, all_graphs)
    sync(disable_transitive=True)
    build('nontransitive', 4, all_graphs)
    project.write_text(project.read_text().replace('</PropertyGroup>',
        '<ProduceReferenceAssembly>false</ProduceReferenceAssembly></PropertyGroup>'))
    sync()
    build('implementation', 4, all_graphs)
    leaf.write_text(leaf.read_text().replace('=> 2', '=> 3'))
    build('implementation-edit', 6, all_graphs)


if __name__ == '__main__':
    with tempfile.TemporaryDirectory(prefix='external-projects-') as temporary:
        check(Path(temporary).resolve())
