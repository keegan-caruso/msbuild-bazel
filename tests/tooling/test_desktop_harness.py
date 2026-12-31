"""Portable checks for the Python fixture host used by recovery probes."""
import hashlib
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

    def test_digest(self):
        for payload in (b"", b"0123456789abcdef" * 100000):
            file = self.root / "sample.bin"
            file.write_bytes(payload)
            self.assertEqual(host.digest(file), hashlib.sha256(payload).hexdigest())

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

    @patch.object(host.platform, 'system', return_value='Windows')
    @patch.object(host.platform, 'machine')
    def test_platform_is_explicit_only_on_windows(self, machine, system):
        with patch.object(host, 'WINDOWS', True):
            for arch, rid in [('AMD64', 'win-x64'), ('x86_64', 'win-x64'), ('ARM64', 'win-arm64'), ('aarch64', 'win-arm64')]:
                machine.return_value = arch
                self.assertIn(f'platforms=["{rid}"]', host.sdk_declaration(global_json='//:global.json'))
                self.assertIn(f'platforms=["{rid}"]', host.sdk_declarations(version='11.0.101'))
            machine.return_value = 'unknown'
            self.assertRaisesRegex(ValueError, 'Unsupported Windows', host.sdk_declaration, version='11.0.101')
            self.assertRaisesRegex(ValueError, 'Unsupported fixture', host.sdk_declarations)
        with patch.object(host, 'WINDOWS', False):
            self.assertNotIn('platforms=', host.sdk_declaration(version='11.0.101'))
        self.assertRaises(ValueError, host.sdk_declaration, version='11.0.101', global_json='//:global.json')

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
