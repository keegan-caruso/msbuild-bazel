"""Compare Bazel partition recovery across staged, direct and split graph actions."""

import argparse
import json
import platform
import re
import stat
import subprocess
import threading
import time
from pathlib import Path

from external_projects import execution_records, hashes
from fixture_host import bazel_environment, bazel_startup
from linux_action_recovery import Cache
from partition_benchmark import branch_groups
from qualify import DOTNET, ROOT, run


def measure(root, out, lane, server, controls, stable, baseline):
    rules = baseline or ROOT
    url = f'http://127.0.0.1:{server.server_port}'
    groups = branch_groups([8] * 8)
    if lane == 'split':
        # Expose the hot leaf and its consumer as separate Bazel actions.
        for name, project in [('leaf', 'Leaf1/Leaf1.csproj'), ('middle', 'Middle0/Middle0.csproj')]:
            groups['branch0'].remove(project)
            groups[name] = [project]
    build = root / 'BUILD.bazel'
    source = root / 'Leaf1/Code.cs'
    before, original = build.read_bytes(), source.read_bytes()
    body = original.replace(b'=> 1;', b'=> 42;', 1)
    api = body.replace(b' }', b' public static int Extra() => 123; }', 1)
    assert original != body and api != body
    try:
        staging = 'sandbox_inputs=False, ' if lane == 'staged' and not stable else ''
        if baseline and not stable and lane != 'staged':
            staging = 'sandbox_inputs=True, '
        declaration = (
            f'\napp_graph(name="recovery", profile_build=True, cache_restore={not stable}, '
            f'linux_stable_paths={stable}, {staging}partitions={json.dumps(groups)})\n')
        if lane == 'default':
            declaration = '\napp_graph(name="recovery", profile_build=True)\n'
        build.write_bytes(before + declaration.encode())
        for case, content in [('seed', original), ('recovery', original), ('noop', original), ('body', body), ('api', api)]:
            read_only = case in ('recovery', 'noop')
            with server.lock:
                server.phase = 'consumer' if read_only else 'seed'
            if case != 'noop':
                source.write_bytes(content)
            base = out / ('producer' if case == 'seed' else 'consumer')
            trace = out / (case + '.json')
            command = bazel_startup('--batch', '--output_base=' + str(base)) + [
                'build', '//:recovery', '--override_module=rules_msbuild=' + str(rules),
                '--output_groups=+workspace,+diagnostics', '--jobs=4', '--local_resources=cpu=4',
                '--extra_execution_platforms=//:restricted', '--disk_cache=',
                '--remote_cache=' + url, '--remote_cache_async=false', '--remote_max_connections=8',
                '--remote_download_outputs=all', '--remote_upload_local_results=' + ('false' if read_only else 'true'),
                '--execution_log_json_file=' + str(trace)]
            if stable:
                command.append('--strategy=MSBuildGraph=linux-sandbox')
            log = out / (case + '.log')
            if platform.system() == 'Darwin':
                command = ['/usr/bin/time', '-l', *command]
            start = time.monotonic()
            with log.open('w') as stream:
                subprocess.run(command, cwd=root, env=bazel_environment(), stdout=stream,
                               stderr=subprocess.STDOUT, check=True)
            seconds = round(time.monotonic() - start, 3)
            output = root / 'bazel-bin'
            workspace = output / 'recovery.graph/workspace'
            files = {str(path): (digest.hex(), stat.S_IMODE((workspace / path).stat().st_mode))
                     for path, digest in hashes(workspace).items()}
            (out / (case + '.outputs.json')).write_text(json.dumps(files, sort_keys=True) + '\n')
            assert len(files) == 580 and files == controls.setdefault(case, files), (lane, case)
            value = run(DOTNET, workspace / 'Entry/bin/Release/net11.0/Entry.dll').stdout.strip()
            assert int(value) == (80 if case in ('seed', 'recovery', 'noop') else 121), value
            records = list(execution_records(trace))
            actions = [r for r in records if r['mnemonic'] == 'MSBuildGraph']
            restores = [r for r in records if r['mnemonic'] == 'MSBuildGraphRestore']
            executed = [r for r in actions if not r.get('cacheHit')]
            reports = []
            for action in executed:
                graph = next(path for path in action['listedOutputs'] if '.graph/' in path or path.endswith('.graph'))
                target = graph.split('.graph', 1)[0].rsplit('/', 1)[-1]
                reports.append(json.loads((output / (target + '.graph/report.json')).read_text()))
            row = dict(seconds=seconds, lane=lane, case=case, stable=stable, executed=len(executed),
                       actionHits=len(actions) - len(executed), files=len(files), cacheBytes=server.used)
            row.update(spawns=len(records), logicalInputBytes=sum(
                int(item.get('digest', {}).get('sizeBytes', 0)) for record in records for item in record.get('inputs', [])))
            row.update(artifactBytes=sum((workspace / path).stat().st_size for path in files),
                       restoreExecuted=sum(not r.get('cacheHit') for r in restores),
                       restoreHits=sum(bool(r.get('cacheHit')) for r in restores))
            if case == 'recovery':
                row.update(acReads=server.reads['consumer', 'ac'], casReads=server.reads['consumer', 'cas'])
            if platform.system() == 'Darwin':
                row['maxRssBytes'] = int(re.search(r'(\d+)\s+maximum resident set size', log.read_text()).group(1))
            if case == 'seed':
                runner = next((base / 'execroot/_main/bazel-out').glob('*/bin/**/*.runner/GraphBuild.dll'))
                row['runnerBytes'] = runner.stat().st_size
                row['runnerTreeBytes'] = sum(f.stat().st_size for f in runner.parent.rglob('*') if f.is_file())
            for key in ('compilerTasks', 'runnerAllocatedBytes'):
                row[key] = sum(report[key] for report in reports)
            print(json.dumps(row), flush=True)
            (out / (case + '.summary.json')).write_text(json.dumps(row, indent=2) + '\n')
            if case == 'recovery':
                # A historical baseline can miss the action cache. Record its
                # actual work without crediting it as successful recovery.
                if not baseline:
                    assert row['actionHits'] == len(groups) and not executed, row
                assert row['acReads'] and row['casReads'], row
            if read_only:
                assert files == controls['seed'] and not row['restoreExecuted'], row
                if case == 'noop':
                    assert not executed, row
                assert not any(phase == 'consumer' and method == 'PUT' for phase, method, _ in server.counts), row
            if not stable:
                assert row['restoreExecuted'] == int(case == 'seed'), row
                assert row['restoreHits'] == int(case == 'recovery'), row
            if case == 'seed':
                assert row['compilerTasks'] == 73, row
            assert not (out / 'cache/rules-msbuild/ac').exists(), row
            if not baseline:
                assert all(not ({'hits', 'misses', 'remote', 'materialization'} & r.keys()) for r in reports), row
            if not stable:
                if lane == 'staged':
                    assert all(r['sandboxInputCount'] is None for r in reports), row
                if lane in ('default', 'split') and case == 'seed' and platform.system() == 'Darwin' and platform.machine() == 'arm64':
                    assert all(r['sandboxInputCount'] for r in reports), row
                    if not baseline:
                        assert sum(r['directReferenceCount'] for r in reports) > 0, row
            if lane == 'default' and case in ('body', 'api'):
                assert row['executed'] == 1 and row['compilerTasks'] == 8, row
            if not baseline and lane == 'split' and case in ('body', 'api'):
                # A complete compiler inventory lets Entry ignore private leaf API edits.
                contract = json.loads((root / 'graph.generated.json').read_text())
                entry = contract['Projects']['Entry/Entry.csproj']['Configurations'][0]
                pruned = not stable and entry.get('CompilerReferencesComplete')
                expected_api = 2 if pruned else 3
                assert row['compilerTasks'] == (1 if case == 'body' else expected_api), row
    finally:
        source.write_bytes(original)
        build.write_bytes(before)


def check_defaults(root):
    """Verify explicit opt-outs and reject custom targets before caching Restore."""
    build = root / 'BUILD.bazel'
    project = root / 'Leaf1/Leaf1.csproj'
    before, original = build.read_bytes(), project.read_bytes()
    try:
        build.write_bytes(before + b"""
app_graph(name="no_plan", partitions=None)
app_graph(name="no_cache", cache_restore=False)
app_graph(name="retained", retain_intermediates=True)
app_graph(name="staged_default", sandbox_inputs=False)
""")
        labels = subprocess.check_output(bazel_startup('--batch', 'query', '//:*'), cwd=root,
                                         env=bazel_environment(), text=True).splitlines()
        for name in ('no_plan', 'no_cache', 'retained'):
            assert f'//:{name}_restore' not in labels and not any(label.startswith(f'//:{name}__') for label in labels)
        assert '//:staged_default_restore' in labels and '//:staged_default__contracts' in labels
        project.write_bytes(original.replace(b'</Project>', b'<Target Name="NotAllowed"/></Project>'))
        result = subprocess.run(bazel_startup('--batch', 'build', '//:sync', '--extra_execution_platforms=//:restricted'),
                                cwd=root, env=bazel_environment(), text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        assert result.returncode and 'Reference inference requires reviewed SDK projects' in result.stdout, result.stdout
    finally:
        build.write_bytes(before)
        project.write_bytes(original)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('workspace', type=Path)
    parser.add_argument('evidence', type=Path)
    parser.add_argument('--defaults', action='store_true', help='Compare staged and implicit inferred plans')
    parser.add_argument('--stable', action='store_true', help='Run all lanes under Linux stable paths')
    parser.add_argument('--baseline-rules', type=Path, help='Compare the pre-retirement a7c8635 checkout using its own synced workspace')
    args = parser.parse_args()
    if args.stable and platform.system() != 'Linux':
        parser.error('Stable paths require Linux')
    if args.defaults and (args.stable or args.baseline_rules):
        parser.error('Defaults require the current portable graph')
    out = args.evidence.resolve()
    out.mkdir()
    controls = {}
    for lane in (('staged', 'default') if args.defaults else ('branch', 'staged', 'split')):
        folder = out / lane
        folder.mkdir()
        with Cache(folder / 'cache', 1024**3) as server:
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            try:
                measure(args.workspace.resolve(), folder, lane, server, controls, args.stable, args.baseline_rules.resolve() if args.baseline_rules else None)
            finally:
                server.shutdown()
                thread.join()
    if args.defaults:
        check_defaults(args.workspace.resolve())


if __name__ == '__main__':
    main()
