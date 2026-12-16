"""Check worker reuse across real Bazel commands in a disposable locked fixture."""

import argparse
import json
from pathlib import Path
import re
import statistics
import subprocess
import time

from external_projects import hashes
from fixture_host import bazel_environment, bazel_startup
from qualify import DOTNET
from roslyn_report import check_diagnostics


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('workspace', type=Path)
    parser.add_argument('output_base', type=Path)
    parser.add_argument('target', help='Fresh direct label without //:')
    parser.add_argument('--edits', type=int, default=5)
    args = parser.parse_args()
    root = args.workspace.resolve()
    source = root / 'Entry/Program.cs'
    original = source.read_bytes()
    if original != b'System.Console.WriteLine(Entry.Value());\n' or args.edits < 2:
        parser.error('Expected an unedited locked fixture and at least two edits')
    build = bazel_startup('--output_base=' + str(args.output_base.resolve()), 'build', '//:' + args.target,
                          '--output_groups=+workspace', '--extra_execution_platforms=//:restricted',
                          '--jobs=4', '--local_resources=cpu=4', '--strategy=MSBuildGraph=worker',
                          '--worker_sandboxing', '--worker_max_instances=MSBuildGraph=1',
                          '--noexperimental_collect_worker_data_in_profiler', '--disk_cache=')
    workspace = root / 'bazel-bin' / (args.target + '.graph/workspace')
    dll = workspace / 'Entry/bin/Release/net11.0/Entry.dll'
    timings = []
    sequence = 0
    worker = None
    try:
        for index in [0, *range(1, args.edits + 1), 0]:
            if worker is not None:
                source.write_bytes(original.replace(b'Entry.Value()', f'Entry.Value() + {index}'.encode()) if index else original)
            start = time.monotonic()
            result = subprocess.run(build, cwd=root, env=bazel_environment(), text=True, stdout=subprocess.PIPE,
                                    stderr=subprocess.STDOUT, timeout=300)
            elapsed = time.monotonic() - start
            if result.returncode:
                raise RuntimeError(result.stdout[-3000:])
            check_diagnostics(result.stdout)
            calls = re.findall(r'^WorkerProbe pid=(\d+) request=(\d+) rss=(\d+)$', result.stdout, re.MULTILINE)
            if len(calls) != (10 if worker is None else 1):
                raise ValueError(f'Expected a fresh Build followed by one partition per edit, got {calls}')
            if worker is None:
                worker = calls[0][0]
                seed = hashes(workspace)
                if len(seed) != 580:
                    raise ValueError('Expected the 73-project workspace')
            elif index:
                timings.append(elapsed)
            print(json.dumps(dict(edit=index, seconds=elapsed, requests=calls)), flush=True)
            for pid, number, _ in calls:
                sequence += 1
                if pid != worker or int(number) != sequence:
                    raise RuntimeError(f'Worker restarted at request {sequence}: {pid}/{number}, expected PID {worker}')
            if result.stdout.count('RoslynLoad pid=') != int(sequence == 10):
                raise ValueError('Compiler load count changed')
            if subprocess.check_output([DOTNET, dll], text=True).strip() != str(80 + index):
                raise ValueError('Stale executable after edit')
        if hashes(workspace) != seed:
            raise ValueError('Reversion changed the workspace')
        print(json.dumps(dict(pid=worker, requests=sequence, medianEditSeconds=statistics.median(timings))))
    finally:
        source.write_bytes(original)


if __name__ == '__main__':
    main()
