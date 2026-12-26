"""Check execution requirements, which Bazel's Starlark Action API omits."""
import json
import os
from pathlib import Path
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[2]
version = subprocess.check_output(['bash', 'scripts/bazel.sh', '--version'], cwd=ROOT, text=True).strip()
expected = 'bazel ' + os.environ.get('USE_BAZEL_VERSION', (ROOT/'.bazelversion').read_text().strip())
assert version in (expected, expected + '- (@non-git)'), (version, expected)
print('Checking execution requirements with ' + version)
result = subprocess.check_output([
    'bash', 'scripts/bazel.sh', 'aquery',
    'mnemonic("MSBuild(Graph|Layout)", set(//tests/analysis:graph //tests/analysis:tool_layout))',
    '--output=jsonproto', '--lockfile_mode=off',
], cwd=ROOT, text=True)
graph = json.loads(result)
labels = {row['id']: row['label'] for row in graph['targets']}
expected = {
    '//tests/analysis:tool_layout': {},
    '//tests/analysis:graph': {'block-network': '1'},
}
seen = set()
for action in graph['actions']:
    label = labels[action['targetId']]
    if label in expected:
        actual = {row['key']: row['value'] for row in action.get('executionInfo', [])}
        assert actual == expected[label], (label, actual)
        seen.add(label)
assert seen == expected.keys(), seen
print('Execution requirements passed')

# Retired options fail during macro expansion, before analysis_test can run.
with tempfile.TemporaryDirectory() as directory:
    repo = Path(directory)
    (repo / 'REPO.bazel').touch()
    for option in ('qualification_cache', 'seed_build_cache'):
        for value in (True, False):
            (repo / 'BUILD.bazel').write_text(
                'load("@@//msbuild:sync.bzl", "msbuild_sync")\n'
                f'msbuild_sync(name = "sync", projects = ["App.csproj"], {option} = {value})\n')
            probe = subprocess.run([
                'bash', 'scripts/bazel.sh', 'query', '@retired//:sync',
                '--inject_repository=retired=' + str(repo), '--lockfile_mode=off',
            ], cwd=ROOT, text=True, capture_output=True, timeout=120)
            if probe.returncode == 0 or 'caches were retired' not in probe.stderr:
                raise AssertionError((option, value, probe.stderr))
print('Retired sync options rejected')
