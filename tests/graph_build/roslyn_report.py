"""Verify one pair of fresh locked SDK builds from the Roslyn experiment."""

import argparse
import json
from pathlib import Path
import re

from external_projects import execution_records, hashes


def check_diagnostics(text):
    failure = re.search(r'warning (?:CS8032|CS8784|CS8785|CS9057|AD0001|AD0002)\b.*', text)
    if failure:
        raise ValueError(failure[0])


def worker_metrics(text, pids, workers):
    loads = re.findall(r'^RoslynLoad pid=(\d+)$', text, re.MULTILINE)
    requests = re.findall(r'^WorkerProbe pid=(\d+) request=(\d+) rss=(\d+)$', text, re.MULTILINE)
    if (len(loads) != workers or set(loads) != set(pids) or len(requests) != 10 or
            {pid for pid, _, _ in requests} != set(pids)):
        raise ValueError('Expected one compiler load per worker and ten responses')
    for pid in loads:
        sequence = sorted(int(n) for process, n, _ in requests if process == pid)
        if sequence != list(range(1, len(sequence) + 1)):
            raise ValueError('Worker requests missing or duplicated')
    return {
        'compilerLoads': len(loads),
        'largestEndOfRequestRssBytes': max(int(rss) for _, _, rss in requests),
    }


def measure(output, target, log, trace, probe, workers=0):
    text = Path(log).read_text()
    check_diagnostics(text)
    elapsed = re.search(r'INFO: Elapsed time: ([\d.]+)s', text)
    if not elapsed or 'Build completed successfully' not in text:
        raise ValueError(f'{target}: missing successful Build')
    pids = re.findall(r'^CompilerProbe pid=(\d+)$', text, re.MULTILINE)
    if (len(pids), len(set(pids))) != ((73, workers or 10) if probe else (0, 0)):
        raise ValueError(f'{target}: unexpected in-process compiler count or reuse')
    spawns = [r for r in execution_records(Path(trace)) if r['mnemonic'] == 'MSBuildGraph']
    paths = list(output.glob(f'{target}__*.graph/report.json'))
    if (any(r['cacheHit'] or r['exitCode'] for r in spawns) or
            {r['targetLabel'] for r in spawns} != {'//:' + p.parent.stem for p in paths}):
        raise ValueError(f'{target}: execution log does not match fresh partition outputs')
    reports = [json.loads(p.read_text()) for p in paths]
    if len(spawns) != 10 or len(reports) != 10 or sum(r['compilerTasks'] for r in reports) != 73:
        raise ValueError(f'{target}: expected ten fresh partitions and 73 compiler tasks')
    files = hashes(output / (target + '.graph/workspace'))
    if len(files) != 580:
        raise ValueError(f'{target}: expected 580 workspace files')
    if workers:
        if any(r['runner'] != 'worker' for r in spawns):
            raise ValueError('Expected worker execution for every partition')
        memory = worker_metrics(text, pids, workers)
    else:
        if any(r['runner'] == 'worker' for r in spawns):
            raise ValueError('Unexpected worker execution')
        memory = {'largestGraphSpawnBytes': max(int(r['metrics']['measuredMemoryPeakBytes']) for r in spawns)}
    return files, {
        'elapsedSeconds': float(elapsed[1]),
        'compilerSeconds': sum(r['compilerSeconds'] for r in reports),
        **memory,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('output', type=Path, help='Fixture bazel-bin directory')
    parser.add_argument('--workers', type=int, choices=range(1, 10),
                        help='Compare a persistent pool of this size against one-shot in-process compilation')
    for side in ('stock', 'probe'):
        parser.add_argument('--' + side, nargs=3, required=True, metavar=('TARGET', 'LOG', 'EXECUTION_JSON'))
    args = parser.parse_args()
    before, stock = measure(args.output, *args.stock, probe=bool(args.workers))
    after, probe = measure(args.output, *args.probe, probe=True, workers=args.workers or 0)
    if before != after:
        raise ValueError('Workspace paths or contents differ')
    print(json.dumps({'matchingFiles': len(before), 'stock': stock, 'probe': probe}, indent=2))


if __name__ == '__main__':
    main()
