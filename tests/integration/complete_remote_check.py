"""Check actual spawn cache hits, recovered bytes/modes and fresh test execution."""
import hashlib
import json
from pathlib import Path
import socket
import sys

phase, case, token, seed, logs, results = sys.argv[1:]
logs, results = Path(logs), Path(results)
text = (logs / (case + '.execution.json')).read_text()
decoder, actions = json.JSONDecoder(), []
while text.strip():
    row, end = decoder.raw_decode(text.lstrip())
    text = text.lstrip()[end:]
    actions.append(row)

def selected(mnemonic):
    return [row for row in actions if row.get('mnemonic') == mnemonic]

restore, graph = selected('MSBuildGraphRestore'), selected('MSBuildGraph')
report = json.loads(Path('bazel-bin/graph.graph/report.json').read_text())
artifact = Path('bazel-bin/graph.graph/workspace')
intermediates = artifact.parent / 'intermediates'
files = {}
for tree in (artifact, intermediates):
    for path in tree.rglob('*'):
        if not path.is_file() or path.name.endswith('.AssemblyReference.cache'):
            continue
        relative = str(path.relative_to(tree))
        assert relative not in files, relative
        files[relative] = {'sha256': hashlib.sha256(path.read_bytes()).hexdigest(), 'mode': path.stat().st_mode & 0o777}
assert report['evaluatedProjects'] >= 3 and 'hits' not in report, report
assert report['preparedRestore'] and files
for project in ['src/Library', 'src/App', 'tests/Tests']:
    assert (intermediates / project / 'obj/Release/net10.0/import-state.txt').read_text().strip() == 'True', 'Authored import-list entry was lost'
assert any(not row.get('cacheHit') for row in selected('TestRunner')), 'Tests must execute afresh'
if phase == 'producer':
    assert len(restore) == len(graph) == 1 and not restore[0].get('cacheHit') and not graph[0].get('cacheHit'), [(r.get('mnemonic'), r.get('cacheHit'), r.get('runner')) for r in restore + graph]
else:
    expected = json.loads(Path(seed).read_text())
    assert expected['machine'] != socket.gethostname() and expected['workspace'] != str(Path.cwd()), 'Require an independent relocated consumer'
    if case in ['consumer', 'fresh-build']:
        assert files == expected['files'], 'Recovered bytes/modes differ'
        assert len(restore) == 1 and restore[0].get('cacheHit') and restore[0]['runner'] == 'remote cache hit', restore
        assert len(graph) == 1, graph
    if case == 'consumer':
        assert graph[0].get('cacheHit') and graph[0]['runner'] == 'remote cache hit', graph
    elif case == 'fresh-build':
        assert not graph[0].get('cacheHit'), graph
    elif case in ['body', 'failure-recovery', 'failure-fresh']:
        assert not any(not row.get('cacheHit') for row in restore), restore
        assert len(graph) == 1 and not graph[0].get('cacheHit'), graph
        assert files['src/Library/bin/Release/net10.0/Library.dll'] != expected['files']['src/Library/bin/Release/net10.0/Library.dll']
        assert files['src/Library/obj/Release/net10.0/ref/Library.dll'] == expected['files']['src/Library/obj/Release/net10.0/ref/Library.dll']
        if case == 'failure-fresh':
            assert files == json.loads((results / 'failure-recovery.json').read_text())['files'], 'Failure recovery differs from fresh evaluation'
    elif case == 'api':
        assert not any(not row.get('cacheHit') for row in restore), restore
        assert len(graph) == 1 and not graph[0].get('cacheHit'), graph
        assert files['src/Library/obj/Release/net10.0/ref/Library.dll'] != expected['files']['src/Library/obj/Release/net10.0/ref/Library.dll']
record = {'machine': socket.gethostname(), 'workspace': str(Path.cwd()), 'token': token, 'case': case, 'files': files,
          'restore': [{'cacheHit': r.get('cacheHit', False), 'runner': r['runner']} for r in restore],
          'graph': [{'cacheHit': r.get('cacheHit', False), 'runner': r['runner']} for r in graph]}
results.mkdir(parents=True, exist_ok=True)
(results / (case + '.json')).write_text(json.dumps(record, indent=2) + '\n')
print('PASS:', case, record['restore'], record['graph'], 'files', len(files))
