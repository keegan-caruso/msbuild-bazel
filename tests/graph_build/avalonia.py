"""Build and run an Avalonia macOS window before and after a compiled XAML edit."""
import argparse
from hashlib import sha256
import json
import platform
import shutil
import subprocess

from pathlib import Path
from fixture_host import ROOT, bazel_environment, bazel_startup


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path)
    args = parser.parse_args()
    if (platform.system(), platform.machine()) != ('Darwin', 'arm64'):
        parser.error('Run from a macOS ARM64 graphical login session.')
    directory = args.directory.resolve()
    directory.mkdir(parents=True, exist_ok=False)
    workspace = directory / 'workspace'
    shutil.copytree(ROOT / 'tests/fixtures/avalonia', workspace)
    module = workspace / 'MODULE.bazel'
    module.write_text(module.read_text().replace('"RULES_PATH"', json.dumps(str(ROOT))))
    startup = bazel_startup('--ignore_all_rc_files', f'--output_base={directory / "bazel"}')

    def run(log, *arguments):
        with (directory / log).open('w') as output:
            subprocess.run(startup + list(arguments), cwd=workspace, env=bazel_environment(),
                           stdout=output, stderr=subprocess.STDOUT, check=True, timeout=600)

    try:
        run('sync.log', 'run', '--jobs=2', '//:sync')
        with (workspace / 'BUILD.bazel').open('a') as build:
            build.write('\nload(":graph.generated.bzl", "app_graph")\n'
                        'load("@rules_msbuild//msbuild:defs.bzl", "msbuild_graph_binary")\n'
                        'app_graph(name="graph")\n'
                        'msbuild_graph_binary(name="app", graph=":graph", project="App/App.csproj")\n')
        hashes = []
        for version in ('desktop-v1', 'desktop-v2'):
            if version == 'desktop-v2':
                markup = workspace / 'App/MainWindow.axaml'
                markup.write_text(markup.read_text().replace('desktop-v1', version))
            log = version + '.log'
            run(log, 'run', '--jobs=2', '//:app')
            receipt = f'platform=NSWindow content={version} clicks=2'
            assert receipt in (directory / log).read_text().splitlines(), log
            assembly = workspace / 'bazel-bin/graph.graph/workspace/App/bin/Release/net11.0/App.dll'
            hashes.append(sha256(assembly.read_bytes()).hexdigest())
            print(receipt, hashes[-1], flush=True)
        assert hashes[0] != hashes[1], 'The markup edit did not change the compiled assembly'
        run('sync-check.log', 'run', '--jobs=2', '//:sync', '--', '--check')
    finally:
        run('shutdown.log', 'shutdown')


if __name__ == '__main__':
    main()
