"""Prepare a public graph design-time snapshot for a real editor client.

This driver does not implement an LSP client. Open its exported solution with a
normal C# editor/language server; use --edited for the second graph state.
"""
import argparse
import hashlib
import importlib.util
import json
from pathlib import Path
import shutil
import subprocess
import time
import xml.etree.ElementTree as ET

from qualify import ROOT, SDK, fixture
from fixture_host import bazel_environment, bazel_startup, sdk_declaration


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path)
    parser.add_argument('--edited', action='store_true')
    args = parser.parse_args()
    base = args.directory.resolve()
    root = base / 'producer'
    if not args.edited:
        base.mkdir(parents=True, exist_ok=False)
        root.mkdir()
        fixture(root)
        (root / 'P0/Code.cs').write_text('''namespace Shared;
public static class Api
{
#if GRAPH_EDITED
    public static string Value => "graph edit";
#else
    public static int Value => 7;
#endif
}
''')
        (root / 'P1/Code.cs').write_text('namespace Middle; public static class Relay { public static object Value => Shared.Api.Value; }\n')
        (root / 'P2/Code.cs').write_text('using Shared;\nvar answer = Api.Value;\nSystem.Console.WriteLine(answer);\n')
        shutil.copy(ROOT / 'global.json', root / 'global.json')
        (root / 'MODULE.bazel').write_text(
            'module(name="graph_editor_client")\nbazel_dep(name="rules_msbuild",version="0.0.0")\n'
            f'local_path_override(module_name="rules_msbuild",path={json.dumps(str(ROOT))})\n'
            'dotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")\n'
            + sdk_declaration(global_json='//:global.json')
            + 'use_repo(dotnet,"dotnet")\nregister_toolchains("@dotnet//:all")\n')
        (root / 'BUILD.bazel').write_text('load("@rules_msbuild//msbuild:sync.bzl","msbuild_sync")\nmsbuild_sync(name="sync",projects=["P2/P2.csproj"])\n')
    phase = 'edited' if args.edited else 'cold'
    (root / 'Directory.Build.props').write_text('<Project><PropertyGroup><LangVersion>latest</LangVersion>'
        f'<DefineConstants>GRAPH_{phase.upper()}</DefineConstants></PropertyGroup></Project>')
    startup = bazel_startup('--batch', '--output_user_root=' + str(base / 'bazel-user'))
    environment = bazel_environment()

    def bazel(*arguments):
        start = time.monotonic()
        result = subprocess.run(startup + list(arguments), cwd=root, env=environment, text=True, capture_output=True, timeout=600)
        (base / (phase + '-' + arguments[0] + '.log')).write_text(result.stdout + result.stderr)
        assert result.returncode == 0, result.stdout + result.stderr
        return time.monotonic() - start

    bazel('run', '//:sync')
    if not args.edited:
        build = root / 'BUILD.bazel'
        build.write_text(build.read_text() + 'load(":graph.generated.bzl","app_graph")\napp_graph(name="editor",target="DesignTimeBuild")\n')
    seconds = bazel('build', '//:editor', '--jobs=2', '--execution_log_json_file=' + str(base / (phase + '-execution.json')))
    graph = root / 'bazel-bin/editor.graph'
    report = json.loads((graph / 'report.json').read_text())
    assert report['designTimeBuild'] and len(report['projects']) == 3
    assert all('GRAPH_' + phase.upper() in p['defineConstants'].split(';') for p in report['projects'])
    assert not list((graph / 'workspace').rglob('*.dll')), 'Design-time producer compiled an assembly'
    spec = importlib.util.spec_from_file_location('graph_editor_export', ROOT / 'examples/graph-editor/export.py')
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    output = base / phase
    solution = module.export(graph / 'report.json', graph / 'workspace', SDK, output)
    # A normal SDK evaluation would fail on this copied missing import. The
    # editor must consume the import-free graph descriptors instead.
    canary = output / 'workspace/Directory.Build.props'
    canary.write_text('<Project><Import Project="graph-editor-must-not-import.props" /></Project>')
    exported = output / 'graph-editor.json'
    metadata = json.loads(exported.read_text())
    metadata['files']['workspace/Directory.Build.props'] = hashlib.sha256(canary.read_bytes()).hexdigest()
    metadata['qualificationControl'] = 'Copied props imports a nonexistent file; generated project descriptors have no imports'
    exported.write_text(json.dumps(metadata, indent=2) + '\n')
    assert not any(node.tag in ('Import', 'UsingTask') for path in (output / 'workspace').rglob('*.csproj')
                   for node in ET.parse(path).getroot())
    (base / (phase + '-receipt.json')).write_text(json.dumps({'phase': phase, 'buildSeconds': seconds,
        'reportSHA256': hashlib.sha256((graph / 'report.json').read_bytes()).hexdigest(),
        'projects': [p['project'] for p in report['projects']], 'solution': str(solution),
        'sourceSHA256': hashlib.sha256((root / 'P0/Code.cs').read_bytes()).hexdigest()}, indent=2) + '\n')
    print(solution)


if __name__ == '__main__':
    main()
