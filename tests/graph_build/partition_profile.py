"""Convert measured partition actions into explicit ProjectSync mapping weights."""

import argparse
import json
from pathlib import Path
from statistics import median


def calibrate(graph, cases, edits):
    paths = {p['path'] for p in graph['projects']}
    groups = graph['benchmarkGroups']
    samples = {name: [] for name in groups}
    if set(edits) - paths:
        raise ValueError('Unknown edit paths')
    for case in cases:
        for action in case['actions']:
            target = action['target']
            if target not in groups or action['compilerTasks'] != len(groups[target]):
                raise ValueError('Profile needs complete compiler counts for ' + target)
            samples[target].append(action)
    if not all(samples.values()):
        raise ValueError('Profile needs a clean build of every group')

    # Separate fixed overhead from the extra cost of staging a large closure.
    # Execution time is measured for the whole action, so apportion it evenly.
    projects = {}
    overhead = []
    for target, members in groups.items():
        records = samples[target]
        execution = median(a['executionSeconds'] for a in records)
        compile_cost = max(1, round(execution * 1000 / len(members)))
        for path in members:
            projects[path] = {'compileCost': compile_cost, **edits.get(path, {})}
        external = records[0]['externalCount']
        overhead.append((external, median((a['actionSeconds'] - a['executionSeconds']) * 1000 for a in records)))
    if projects.keys() != paths or sum(map(len, groups.values())) != len(paths):
        raise ValueError('Incomplete profile ownership')
    minimum = min(n for n, _ in overhead)
    base = median(t for n, t in overhead if n == minimum)
    slopes = [(t - base) / (n - minimum) for n, t in overhead if n - minimum >= 8]
    if not slopes:
        raise ValueError('Need groups with different external dependency counts to estimate staging')
    external_cost = max(0, round(median(slopes)))
    return {'version': 1, 'graphId': graph['graphId'], 'setupCost': max(1, round(base - minimum * external_cost)),
            'externalCost': external_cost, 'projects': projects}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path, help='Completed partition_benchmark.py run')
    parser.add_argument('--edits', type=Path, help='Project paths mapped to bodyEdits and apiEdits')
    args = parser.parse_args()
    graph = json.loads((args.directory / 'graph.json').read_text())
    cases = [json.loads(path.read_text()) for path in sorted(args.directory.glob('*.json'))
             if path.name != 'graph.json' and path.with_suffix('.profile.gz').is_file()]
    edits = json.loads(args.edits.read_text()) if args.edits else {}
    if any(set(value) - {'bodyEdits', 'apiEdits'} for value in edits.values()):
        parser.error('Expected only bodyEdits and apiEdits')
    print(json.dumps(calibrate(graph, cases, edits), indent=2, sort_keys=True))


if __name__ == '__main__':
    main()
