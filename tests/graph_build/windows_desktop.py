"""Native x64 public graph WPF/WinForms smoke; retain logs in a fresh directory.

Requires the pinned native Windows SDK/Bazelisk and Git Bash. Exercises STA
controls and compiled WPF XAML under the caller's desktop; not an interactive
rendering, deployment or designer qualification.
"""
import argparse
import json
import os
import platform
from pathlib import Path
import shutil

from fixture_host import BazelWorkspace, ROOT, bazel_environment, digest, read_execution_log


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path)
    args = parser.parse_args()
    if os.name != 'nt' or platform.machine().lower() not in ['amd64', 'x86_64']:
        parser.error('Native Windows x64 execution is required')
    base = args.directory.resolve()
    base.mkdir(parents=True, exist_ok=False)
    workspace = base / 'workspace'
    shutil.copytree(ROOT / 'tests/fixtures/windows-desktop', workspace)
    module = workspace / 'MODULE.bazel'
    module.write_text(module.read_text().replace('"RULES_PATH"', json.dumps(str(ROOT))))
    env = bazel_environment()
    with BazelWorkspace(workspace, base / 'bazel', log_dir=base) as ws:
        ws.bazel('sync', 'run', '//:sync', '--remote_cache=', '--disk_cache=')
        ws.bazel('sync-check', 'run', '//:sync', '--', '--check')
        contract = json.loads((workspace / 'graph.generated.json').read_text())
        assert 'WpfApp/MainWindow.xaml' in json.dumps(contract), 'Compiled XAML input is not declared'
        build = workspace / 'BUILD.bazel'
        build.write_text(build.read_text() + '''
load(":graph.generated.bzl", "app_graph")
load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary")
app_graph(name="graph", profile_build=True, retain_intermediates=True)
msbuild_graph_binary(name="wpf", graph=":graph", project="WpfApp/WpfApp.csproj")
msbuild_graph_binary(name="forms", graph=":graph", project="FormsApp/FormsApp.csproj")
''')
        results = []
        original = None
        for version in ['v1', 'v2']:
            if version == 'v2':
                for name in ['Logic/Message.cs', 'WpfApp/MainWindow.xaml', 'WpfApp/Program.cs']:
                    path = workspace / name
                    path.write_text(path.read_text().replace('v1', 'v2'))
            ws.bazel('build-' + version, 'build', '//:graph', '--output_groups=+intermediates,+diagnostics', '--remote_cache=', '--disk_cache=',
                '--execution_log_json_file=' + str(base / ('execution-' + version + '.json')))
            actions = read_execution_log(base / ('execution-' + version + '.json'))
            executed = [action for action in actions if action.get('mnemonic') == 'MSBuildGraph']
            assert len(executed) == 1 and not executed[0].get('cacheHit') and executed[0].get('exitCode', 0) == 0, executed
            graph = workspace / 'bazel-bin/graph.graph'
            staged = graph / 'workspace'
            report = json.loads((graph / 'report.json').read_text())
            (base / ('graph-' + version + '.json')).write_text(json.dumps(report, indent=2))
            wpf = ws.bazel('wpf-' + version, 'run', '//:wpf')
            forms = ws.bazel('forms-' + version, 'run', '//:forms')
            assert f'WPF:STA:compiled-xaml-{version}:desktop-{version}:2' in wpf, wpf
            assert f'WINFORMS:STA:desktop-{version}:2' in forms, forms
            baml_name = 'WpfApp/obj/Release/net11.0-windows/MainWindow.baml'
            baml = graph / 'intermediates' / baml_name
            assert baml.is_file(), 'WPF markup compiler did not emit BAML'
            hashes = {name: digest(staged / name) for name in [
                'WpfApp/bin/Release/net11.0-windows/WpfApp.dll',
                'FormsApp/bin/Release/net11.0-windows/FormsApp.dll',
                'Logic/bin/Release/net11.0/Logic.dll']}
            hashes[baml_name] = digest(baml)
            if original:
                for name in [baml_name, 'Logic/bin/Release/net11.0/Logic.dll']:
                    assert hashes[name] != original[name], 'Edited input did not change output: ' + name
            original = hashes
            results.append(dict(version=version, hashes=hashes, graph=report))
            print('PASS:', version, 'public graph, compiled XAML, WPF/WinForms STA events', flush=True)
        ws.bazel('edited-sync-check', 'run', '//:sync', '--', '--check')
        (base / 'result.json').write_text(json.dumps(dict(sdk='11.0.100', bazel=env['USE_BAZEL_VERSION'],
            runs=results, receipts=ws.receipts), indent=2))


if __name__ == '__main__':
    main()
