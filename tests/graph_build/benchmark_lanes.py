"""Benchmark lanes report retained state and restore scope explicitly."""
import json
from pathlib import Path
import sys
import tempfile

from qualify import ROOT, fixture, run


def main():
    with tempfile.TemporaryDirectory(prefix='graph-lanes-') as temporary:
        base = Path(temporary).resolve()
        for name, raw_state in [('warm', 'warm'), ('cold', 'clean')]:
            root = base / name
            root.mkdir()
            contract = fixture(root)
            (root / '.nuget').mkdir(exist_ok=True)
            (root / '.nuget/stale-marker').write_text('disposable old package expansion')
            # Authored JSON can contain comments. Capture exact text for
            # diagnostics instead of assuming every .json is strict JSON.
            (root / 'P2/settings.json').write_text('{ // authored comment\n  "value": 1\n}\n')
            project = root / 'P2/P2.csproj'
            project.write_text(project.read_text().replace('</Project>',
                '<ItemGroup><None Update="settings.json" CopyToOutputDirectory="Always" /></ItemGroup></Project>'))
            contract['Projects']['P2/P2.csproj']['Inputs'].append('P2/settings.json')
            manifest = base / (name + '.json')
            manifest.write_text(json.dumps(contract))
            edits = base / 'edits.json'
            edits.write_text(json.dumps([{'name': 'body', 'path': 'P0/Code.cs', 'before': '=> 1;', 'after': '=> 2;', 'sampleAfter': '=> 2${sample};'}]))
            results = base / (name + '-results')
            run(sys.executable, ROOT / 'tests/graph_build/upstream_edits.py', root, manifest, edits, results,
                '--samples', '2', '--raw-state', raw_state, '--raw-restore', '--profile', '--package-state', 'fresh')
            assert not (root / '.nuget/stale-marker').exists()
            rows = json.loads((results / 'summary.json').read_text())
            assert len(rows) == 2 and rows[0]['name'] != rows[1]['name']
            for row in rows:
                assert row['packageState'] == 'fresh'
                assert row['rawState'] == raw_state
                assert row['rawRestoreSeconds'] > 0 and row['rawEndToEndSeconds'] > row['rawBuildSeconds']
                assert not row['missing'] and not row['extra'] and not row['changed'], row
                assert row['graph']['operations'] is not None


if __name__ == '__main__':
    main()
