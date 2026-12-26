"""The graph sandbox exposes its own processes, not the broker's /proc view."""
import json
import os
from pathlib import Path
import subprocess
import tempfile

from qualify import ROOT


def main():
    assert os.uname().sysname == 'Linux'
    with tempfile.TemporaryDirectory(prefix='graph-sandbox-') as temporary:
        root = Path(temporary)
        for name in ['sdk', 'runner', 'output/workspace', 'scratch', 'prepared/prepared/.nuget']:
            (root / name).mkdir(parents=True)
        (root / 'sdk/dotnet').write_text('''#!/bin/bash
set -eu
if [[ $3 == stage-packages ]]; then
    mkdir -p "$5/.nuget"
    cp "$4/.nuget/payload" "$5/.nuget/payload"
    exit 0
fi
test ! -e /__rules_msbuild_graph/scratch/staged
readlink /proc/self/ns/pid > /__rules_msbuild_graph/output/self-pid.txt
readlink /proc/1/ns/pid > /__rules_msbuild_graph/output/init-pid.txt
printf scratch > /__rules_msbuild_graph/scratch/writable
printf temporary > /tmp/writable
test "$(cat /__rules_msbuild_graph/output/workspace/.nuget/payload)" = original
if touch /__rules_msbuild_graph/sdk/should-not-write 2>/dev/null; then exit 9; fi
if touch /__rules_msbuild_graph/output/workspace/.nuget/should-not-write 2>/dev/null; then exit 10; fi
if touch /__rules_msbuild_graph/prepared/prepared/.nuget/should-not-write 2>/dev/null; then exit 11; fi
''')
        (root / 'sdk/dotnet').chmod(0o755)
        (root / 'runner/GraphBuild.dll').write_text('sandbox entry point fixture')
        (root / 'contract.json').write_text('{}')
        (root / 'prepared/prepared/manifest.json').write_text('{}')
        (root / 'prepared/prepared/.nuget/payload').write_text('original')
        host = os.readlink('/proc/self/ns/pid')
        subprocess.run(['bash', ROOT / 'msbuild/graph-sandbox.sh'], check=True, env=dict(
            os.environ, GRAPH_SDK=str(root / 'sdk'), GRAPH_RUNNER=str(root / 'runner'),
            GRAPH_OUTPUT=str(root / 'output'), GRAPH_CONTRACT=str(root / 'contract.json'),
            GRAPH_SCRATCH=str(root / 'scratch'), GRAPH_TARGET='Build', GRAPH_PREPARED=str(root / 'prepared')))
        current = (root / 'output/self-pid.txt').read_text().strip()
        init = (root / 'output/init-pid.txt').read_text().strip()
        assert current == init and current != host, (host, current, init)
        assert not (root / 'sdk/should-not-write').exists()
        assert not (root / 'prepared/prepared/.nuget/should-not-write').exists()
        assert (root / 'prepared/prepared/.nuget/payload').read_text() == 'original'
        assert (root / 'scratch/child/writable').read_text() == 'scratch'
        print(json.dumps({'host': host, 'sandbox': current}))
        print('PASS: separate PID namespace, private proc view, read-only SDK/package mounts and writable scratch')


if __name__ == '__main__':
    main()
