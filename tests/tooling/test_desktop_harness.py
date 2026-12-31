"""Portable checks for the Python fixture host used by recovery probes."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'tests/graph_build'))
import fixture_host as host


class FixtureHost(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        environment = patch.dict(os.environ, {}, clear=True)
        environment.start()
        self.addCleanup(environment.stop)

    @patch.object(host, 'WINDOWS', False)
    def test_bazelisk_selection_and_batch_startup_options(self):
        self.assertEqual(host.bazel_startup('query', '//...'), ['bazelisk', 'query', '//...'])
        launcher = '/custom path/bazelisk'
        os.environ.update(RULES_MSBUILD_BAZELISK=launcher, RULES_MSBUILD_BAZEL_MODE='batch')
        flags = ['--output_base=/tmp/base with spaces', '--output_user_root=/tmp/user']
        for args in (flags, ['--batch', *flags]):
            self.assertEqual(host.bazel_startup(*args), [launcher, '--batch', *flags])
        self.assertEqual(host.bazel_startup('--version'), [launcher, '--version'])
        args = ['run', '//:app', '--', '--batch']
        self.assertEqual(host.bazel_startup(*args), [launcher, '--batch', *args])
        os.environ['RULES_MSBUILD_BAZEL'] = '/tools/bazel'
        self.assertEqual(host.bazel_startup('info'), ['/tools/bazel', '--batch', 'info'])
        os.environ['RULES_MSBUILD_BAZEL_MODE'] = 'invalid'
        self.assertRaisesRegex(ValueError, 'RULES_MSBUILD_BAZEL_MODE', host.bazel_startup, 'info')

    def test_nested_workspace_uses_rules_pin(self):
        defaults = (ROOT / '.bazelrc').read_text().splitlines()
        self.assertIn('startup --max_idle_secs=120', defaults)
        self.assertIn('test --test_output=errors', defaults)
        expected = (ROOT / '.bazelversion').read_text().strip()
        self.assertEqual(host.bazel_environment()['USE_BAZEL_VERSION'], expected)
        self.assertEqual(host.bazel_environment(USE_BAZEL_VERSION='8.8.0')['USE_BAZEL_VERSION'], '8.8.0')
        os.environ.update(RULES_MSBUILD_BAZEL=sys.executable, RULES_MSBUILD_BAZEL_VERSION='ignored', USE_BAZEL_VERSION='9.4.0')
        self.assertEqual(host.bazel_environment()['USE_BAZEL_VERSION'], '9.4.0')
        os.environ['USE_BAZEL_VERSION'] = ''
        (self.root / '.bazelversion').write_text('0.0.0')
        command = host.bazel_startup('-c', "import os; print(os.getcwd()); print(os.environ['USE_BAZEL_VERSION'])")
        result = subprocess.check_output(command, cwd=self.root, env=host.bazel_environment(), text=True)
        directory, version = result.splitlines()
        self.assertEqual((Path(directory).resolve(), version), (self.root.resolve(), expected))
        self.assertEqual(host.bazel_environment(rules_root=self.root)['USE_BAZEL_VERSION'], '0.0.0')

    @patch.object(host, 'WINDOWS', True)
    def test_windows_launcher(self):
        os.environ['RULES_MSBUILD_BAZEL'] = r'C:\tools space\bazel.exe'
        args = ['--output_base=C:/space directory', 'build']
        self.assertEqual(host.bazel_startup(*args), [r'C:\tools space\bazel.exe', *args])
        os.environ['RULES_MSBUILD_BAZEL'] = 'C:/custom/launcher.sh'
        self.assertRaisesRegex(ValueError, 'RULES_MSBUILD_BASH', host.bazel_startup, 'build')
        os.environ['RULES_MSBUILD_BASH'] = 'C:/Git/bin/bash.exe'
        self.assertEqual(host.bazel_startup('build')[:2], ['C:/Git/bin/bash.exe', 'C:/custom/launcher.sh'])

    def test_iter_and_read_execution_log(self):
        file = self.root / "log"
        for text in ("", "  \r\n "):
            file.write_text(text)
            self.assertEqual(host.read_execution_log(file), [])
        records = [{"mnemonic": "Graph"}, {"nested": {"list": [1, 2]}}, {"text": "a}b{c"}]
        file.write_text(" " + "".join(map(json.dumps, records)) + "\n")
        self.assertEqual(host.read_execution_log(file), records)
        file.write_text(json.dumps(records[0]) + "{broken")
        stream = host.iter_execution_log(file)
        self.assertEqual(next(stream), records[0])
        self.assertRaises(json.JSONDecodeError, next, stream)
        self.assertRaises(json.JSONDecodeError, host.read_execution_log, file)

if __name__ == '__main__':
    unittest.main()
