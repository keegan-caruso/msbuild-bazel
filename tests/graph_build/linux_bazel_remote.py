"""Public Bazel actions recover from HTTP across fresh output bases."""

import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import uuid

from fixture_host import bazel_environment, bazel_startup, digest, read_execution_log
from qualify import DOTNET, ROOT, SDK, fixture, run


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--spawn-strategy', choices=['processwrapper-sandbox', 'linux-sandbox'], default='processwrapper-sandbox')
    parser.add_argument('--remote-cache', required=True)
    parser.add_argument('--phase', choices=['all', 'producer', 'consumer'], default='all')
    parser.add_argument('--fixture-id', type=uuid.UUID, help='Use the same fresh UUID for independent producer and consumer runs')
    args = parser.parse_args()
    if args.phase != 'all' and args.fixture_id is None:
        parser.error('Independent phases require --fixture-id')
    assert os.uname().sysname == 'Linux'
    with tempfile.TemporaryDirectory(prefix='graph-bazel-remote-') as temporary:
        base = Path(temporary).resolve()
        root = base / 'workspace'
        root.mkdir()
        fixture(root)
        with (root / 'Directory.Build.props').open('a') as stream:
            stream.write('<!-- ' + str(args.fixture_id or uuid.uuid4()) + ' -->')
        shutil.copy(ROOT / 'global.json', root / 'global.json')
        (root / 'MODULE.bazel').write_text('module(name="graph_remote")\nbazel_dep(name="rules_msbuild",version="0.0.0")\n'
            f'local_path_override(module_name="rules_msbuild",path={json.dumps(str(ROOT))})\n'
            'dotnet=use_extension("@rules_msbuild//msbuild:extensions.bzl","dotnet")\n'
            'dotnet.sdk(name="dotnet",global_json="//:global.json")\nuse_repo(dotnet,"dotnet")\nregister_toolchains("@dotnet//:all")\n')
        run(DOTNET, ROOT / 'tools/ProjectSync/bin/Release/net11.0/ProjectSync.dll', root, SDK / 'sdk/11.0.100', 'P2/P2.csproj', )
        (root / 'BUILD.bazel').write_text('load(":graph.generated.bzl","app_graph")\n'
            'load("@rules_msbuild//msbuild:defs.bzl","msbuild_graph_binary")\n'
            'app_graph(name="graph",linux_stable_paths=True)\n'
            'msbuild_graph_binary(name="app",graph=":graph",project="P2/P2.csproj")\n')
        digests = []
        steps = [('9.3.3', 'seed', 1), ('9.3.3', 'recover', 1), ('9.3.3', 'edit', 2)]
        if args.phase == 'producer':
            steps = steps[:1]
        elif args.phase == 'consumer':
            steps = steps[1:]
        for step, (version, phase, value) in enumerate(steps):
            if value == 2:
                (root / 'P0/Code.cs').write_text('public class P0 { public static int Value() => 2; }')
            output = base / ('bazel-' + version + '-' + str(step))
            log = base / (phase + '.json')
            command = bazel_startup('--batch', '--ignore_all_rc_files', '--output_base=' + str(output)) + [
                       'run', '//:app', '--spawn_strategy=' + args.spawn_strategy,
                       '--remote_cache=' + args.remote_cache, '--disk_cache=', '--remote_cache_async=false',
                       '--execution_log_json_file=' + str(log),
                       '--remote_accept_cached=false' if phase == 'seed' else '--remote_upload_local_results=false']
            result = subprocess.run(command, cwd=root, env=bazel_environment(USE_BAZEL_VERSION=version), text=True, capture_output=True)
            assert result.returncode == 0, result.stdout + result.stderr
            assert result.stdout.strip().endswith(str(value)), result.stdout
            report = json.loads((root / 'bazel-bin/graph.graph/report.json').read_text())
            graph = [row for row in read_execution_log(log) if row.get('mnemonic') == 'MSBuildGraph']
            assert len(graph) == 1 and bool(graph[0].get('cacheHit')) == (phase == 'recover'), graph
            assert report['evaluatedProjects'] == 3, report
            if phase == 'recover':
                continue
            payload = next((output / 'execroot/_main/bazel-out').glob('*-exec*/bin/**/*.runner/GraphBuild.dll'))
            digests.append(digest(payload))
            print(version, value, json.dumps(report), flush=True)
        assert len(set(digests)) == 1, 'Runner identity must not depend on bootstrap output paths'
        print(json.dumps({'phase': args.phase, 'runnerDigests': digests}), flush=True)
        print('PASS: expected cache counts and app output for ' + args.phase)


if __name__ == '__main__':
    main()
