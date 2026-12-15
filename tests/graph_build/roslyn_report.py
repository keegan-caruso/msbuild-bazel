"""Verify one pair of fresh locked SDK builds from the Roslyn experiment."""

import argparse
import json
from pathlib import Path
import re

from external_projects import execution_records, hashes


def measure(output, target, log, trace, probe):
    text = Path(log).read_text()
    elapsed = re.search(r'INFO: Elapsed time: ([\d.]+)s', text)
    if not elapsed or 'Build completed successfully' not in text:
        raise ValueError(f'{target}: missing successful Build')
    pids = re.findall(r'^CompilerProbe pid=(\d+)$', text, re.MULTILINE)
    if (len(pids), len(set(pids))) != ((73, 10) if probe else (0, 0)):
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
    return files, {
        'elapsedSeconds': float(elapsed[1]),
        'compilerSeconds': sum(r['compilerSeconds'] for r in reports),
        'largestGraphSpawnBytes': max(int(r['metrics']['measuredMemoryPeakBytes']) for r in spawns),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('output', type=Path, help='Fixture bazel-bin directory')
    for side in ('stock', 'probe'):
        parser.add_argument('--' + side, nargs=3, required=True, metavar=('TARGET', 'LOG', 'EXECUTION_JSON'))
    args = parser.parse_args()
    before, stock = measure(args.output, *args.stock, probe=False)
    after, probe = measure(args.output, *args.probe, probe=True)
    if before != after:
        raise ValueError('Workspace paths or contents differ')
    print(json.dumps({'matchingFiles': len(before), 'stock': stock, 'probe': probe}, indent=2))


if __name__ == '__main__':
    main()
