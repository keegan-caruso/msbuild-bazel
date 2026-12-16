"""Configure and check the one-worker 211-project locked fixture."""

import argparse
import json
from pathlib import Path
import re
import subprocess

from external_projects import hashes
from qualify import DOTNET
from roslyn_report import check_diagnostics


def configure(workspace):
    projects = {p.stem: [p.relative_to(workspace).as_posix()] for p in sorted(workspace.glob('*/*.csproj'))}
    build = workspace / 'BUILD.bazel'
    if len(projects) != 211 or 'app_graph(' in build.read_text() or not (workspace / 'graph.generated.bzl').is_file():
        raise ValueError('Expected a newly synchronized --width 14 fixture without appended targets')
    with build.open('a') as stream:
        print('load(":graph.generated.bzl", "app_graph")', file=stream)
        for label in ['stress', 'control']:
            print(f'app_graph(name="{label}", cache_restore=True, profile_build=True, sandbox_inputs=True, '
                  f'partitions={json.dumps(projects)})', file=stream)


def samples(path):
    text = path.read_text()
    check_diagnostics(text)
    calls = re.findall(r'^WorkerProbe pid=(\d+) request=(\d+) rss=(\d+)$', text, re.MULTILINE)
    loads = re.findall(r'^RoslynLoad pid=(\d+)$', text, re.MULTILINE)
    compilers = re.findall(r'^CompilerProbe pid=(\d+)$', text, re.MULTILINE)
    if ('Build completed successfully' not in text or len(loads) != 1 or compilers != loads * 211 or
            sorted((pid, int(n)) for pid, n, _ in calls) != [(loads[0], n) for n in range(1, 212)]):
        raise ValueError('Expected 211 fresh single-project requests on the same worker')
    return {int(n): int(rss) for _, n, rss in calls}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('workspace', type=Path)
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument('--configure', action='store_true')
    group.add_argument('--compare', nargs=2, type=Path, metavar=('NORMAL_LOG', 'GC_LOG'))
    args = parser.parse_args()
    if args.configure:
        configure(args.workspace)
        return
    normal, control = map(samples, args.compare)
    heap = {int(n): int(size) for n, size in re.findall(r'^Memory request=(\d+) heap=(\d+)', args.compare[1].read_text(), re.MULTILINE)}
    if set(heap) != {1, *range(20, 211, 20), 211}:
        raise ValueError('Missing GC checkpoints')
    output = args.workspace / 'bazel-bin'
    seed = hashes(output / 'stress.graph/workspace')
    if not seed or seed != hashes(output / 'control.graph/workspace'):
        raise ValueError('Stress and GC control outputs differ')
    dll = output / 'stress.graph/workspace/Entry/bin/Release/net11.0/Entry.dll'
    if subprocess.check_output([DOTNET, dll], text=True).strip() != '224':
        raise ValueError('Unexpected entry result')
    print('Matching files', len(seed))
    for n in sorted(heap):
        print(n, 'rss', normal[n], 'control rss', control[n], 'live bytes', heap[n])


if __name__ == '__main__':
    main()
