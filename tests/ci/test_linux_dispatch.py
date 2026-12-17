"""Exercise CI phase selection without downloading tools or executing builds."""
import json
import os
from pathlib import Path
import shlex
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]


class LinuxDispatchTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        (self.root / '.bazelversion').write_text('9.3.3\n')
        (self.root / 'scripts').mkdir()
        shutil.copy(ROOT / 'scripts/ci-linux.sh', self.root / 'scripts/ci-linux.sh')
        shutil.copy(ROOT / 'scripts/env.sh', self.root / 'scripts/env.sh')
        shutil.copy(ROOT / 'scripts/validation.sh', self.root / 'scripts/validation.sh')
        commands = self.root / 'commands'
        commands.mkdir()
        # The sandboxed Python path can exceed Linux's shebang length limit.
        recorder = commands / 'record.py'
        recorder.write_text('''import json, os, sys
args = sys.argv[1:]
with open(os.environ['CI_TEST_LOG'], 'a') as log:
    log.write(json.dumps(args) + '\\n')
if os.environ.get('CI_TEST_FAIL') in args:
    sys.exit(17)
''')
        for name in ('git', 'bash', 'python3'):
            command = commands / name
            launch = shlex.join([sys.executable, str(recorder), name])
            command.write_text(f'#!/bin/sh\nexec {launch} "$@"\n')
            command.chmod(0o755)
        self.log = self.root / 'commands.jsonl'
        self.env = dict(os.environ, PATH=str(commands) + os.pathsep + os.environ['PATH'],
                        CI_TEST_LOG=str(self.log))

    def run_phase(self, phase, fail=''):
        result = subprocess.run(['/bin/bash', str(self.root / 'scripts/ci-linux.sh'), phase],
                                env=dict(self.env, CI_TEST_FAIL=fail), capture_output=True, text=True)
        calls = [json.loads(line) for line in self.log.read_text().splitlines()] if self.log.exists() else []
        return result, calls

    def test_quick_omits_acceptance(self):
        result, calls = self.run_phase('quick')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertTrue(any('scripts/check-dotnet.sh' in call for call in calls))
        if sys.platform in ('linux', 'darwin'):
            for suite in ('ci_tests', 'bootstrap_tests', 'source_sdk_tests'):
                self.assertEqual(sum('//tests/suites:' + suite in call for call in calls), 1)
            self.assertFalse(any('tests/ci' in call or 'tests/bootstrap' in call for call in calls))
        self.assertTrue(any('scripts/check-analysis.sh' in call for call in calls))
        self.assertTrue(any('tests/sdk_repository' in call for call in calls))
        self.assertFalse(any('tests/graph_build/acceptance.py' in call for call in calls))

    def test_full_runs_acceptance_once(self):
        result, calls = self.run_phase('full')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(sum('scripts/check-dotnet.sh' in call for call in calls), 1)
        self.assertEqual(sum('tests/graph_build/acceptance.py' in call for call in calls), 1)

    def test_quick_failure_stops_full(self):
        result, calls = self.run_phase('full', fail='scripts/check-dotnet.sh')
        self.assertEqual(result.returncode, 17)
        self.assertFalse(any('tests/graph_build/acceptance.py' in call for call in calls))

    def test_acceptance_does_not_repeat_quick(self):
        result, calls = self.run_phase('acceptance')
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertFalse(any('scripts/check-dotnet.sh' in call for call in calls))
        self.assertTrue(any('tests/graph_build/acceptance.py' in call for call in calls))

    def test_unknown_scope_runs_nothing(self):
        result, calls = self.run_phase('typo')
        self.assertEqual(result.returncode, 2)
        self.assertEqual(calls, [])
