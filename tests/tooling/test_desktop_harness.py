"""Portable unit tests for the shared desktop fixture harness."""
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

import desktop_harness as harness
import fixture_host


class FixtureHost(unittest.TestCase):
    def test_bazelisk_selection_and_batch_startup_options(self):
        with patch.dict(os.environ, {}, clear=True), patch.object(fixture_host, 'WINDOWS', False):
            self.assertEqual(fixture_host.bazel_startup('query', '//...'), ['bazelisk', 'query', '//...'])
            launcher = '/custom path/bazelisk'
            os.environ.update(RULES_MSBUILD_BAZELISK=launcher, RULES_MSBUILD_BAZEL_MODE='batch')
            flags = ['--output_base=/tmp/base with spaces', '--output_user_root=/tmp/user']
            self.assertEqual(fixture_host.bazel_startup(*flags), [launcher, '--batch', *flags])
            self.assertEqual(fixture_host.bazel_startup('--batch', *flags), [launcher, '--batch', *flags])
            self.assertEqual(fixture_host.bazel_startup('--version'), [launcher, '--version'])
            self.assertEqual(fixture_host.bazel_startup('run', '//:app', '--', '--batch'),
                             [launcher, '--batch', 'run', '//:app', '--', '--batch'])
            os.environ['RULES_MSBUILD_BAZEL'] = '/tools/bazel'
            self.assertEqual(fixture_host.bazel_startup('info'), ['/tools/bazel', '--batch', 'info'])
            os.environ['RULES_MSBUILD_BAZEL_MODE'] = 'invalid'
            with self.assertRaisesRegex(ValueError, 'RULES_MSBUILD_BAZEL_MODE'):
                fixture_host.bazel_startup('info')

    def test_repository_startup_defaults(self):
        defaults = (ROOT / '.bazelrc').read_text().splitlines()
        self.assertIn('startup --max_idle_secs=120', defaults)
        self.assertIn('test --test_output=errors', defaults)

    def test_nested_workspace_uses_rules_pin(self):
        with tempfile.TemporaryDirectory() as directory, patch.dict(os.environ, USE_BAZEL_VERSION=''):
            workspace = Path(directory)
            (workspace / '.bazelversion').write_text('0.0.0')
            os.environ.update(RULES_MSBUILD_BAZEL=sys.executable, RULES_MSBUILD_BAZEL_MODE='server',
                              RULES_MSBUILD_BAZEL_VERSION='ignored')
            command = fixture_host.bazel_startup('-c', "import os; print(os.getcwd()); print(os.environ['USE_BAZEL_VERSION'])")
            result = subprocess.check_output(command, cwd=workspace, env=fixture_host.bazel_environment(), text=True)
            directory, version = result.splitlines()
            self.assertEqual(Path(directory).resolve(), workspace.resolve())
            self.assertEqual(version, (ROOT / '.bazelversion').read_text().strip())
            self.assertEqual(fixture_host.bazel_environment(rules_root=workspace)['USE_BAZEL_VERSION'], '0.0.0')

    def test_windows_native_override_and_literal_arguments(self):
        with patch.object(fixture_host, 'WINDOWS', True), patch.dict(os.environ,
                {'RULES_MSBUILD_BAZEL': r'C:\tools space\bazel.exe'}, clear=True):
            self.assertEqual(fixture_host.bazel_startup('--output_base=C:/space directory', 'build'),
                [r'C:\tools space\bazel.exe', '--output_base=C:/space directory', 'build'])

    def test_windows_shell_override_requires_explicit_interpreter(self):
        with patch.object(fixture_host, 'WINDOWS', True), patch.dict(os.environ,
                {'RULES_MSBUILD_BAZEL': 'C:/custom/launcher.sh'}, clear=True):
            with self.assertRaisesRegex(ValueError, 'RULES_MSBUILD_BASH'):
                fixture_host.bazel_startup('build')
            os.environ['RULES_MSBUILD_BASH'] = 'C:/Git/bin/bash.exe'
            self.assertEqual(fixture_host.bazel_startup('build')[:2],
                ['C:/Git/bin/bash.exe', 'C:/custom/launcher.sh'])

    def test_decoded_windows_report_cannot_hide_absolute_paths(self):
        with patch.object(fixture_host, 'WINDOWS', True):
            fixture_host.assert_no_host_paths({'references': ['{sdk}/ref.dll']}, r'C:\tools\sdk')
            for leaked in [r'C:\tools\sdk\ref.dll', 'c:/TOOLS/sdk/ref.dll']:
                with self.assertRaises(AssertionError):
                    fixture_host.assert_no_host_paths({'references': [leaked]}, r'C:\tools\sdk')

    def test_platform_is_explicit_only_on_windows(self):
        with patch.object(fixture_host, 'WINDOWS', True), patch.object(fixture_host.platform, 'machine') as machine:
            for architecture, platform in [('AMD64', 'win-x64'), ('x86_64', 'win-x64'), ('ARM64', 'win-arm64'), ('aarch64', 'win-arm64')]:
                machine.return_value = architecture
                self.assertIn('platforms=["' + platform + '"]', fixture_host.sdk_declaration(global_json='//:global.json'))
            machine.return_value = 'unknown'
            with self.assertRaisesRegex(ValueError, 'Unsupported Windows fixture architecture'):
                fixture_host.sdk_declaration(version='11.0.100')
        with patch.object(fixture_host, 'WINDOWS', False):
            self.assertNotIn('platforms=', fixture_host.sdk_declaration(version='11.0.100'))
        with self.assertRaises(ValueError):
            fixture_host.sdk_declaration(version='11.0.100', global_json='//:global.json')

    def test_bazel_environment_uses_repository_pin_and_preserves_override(self):
        with patch.dict(os.environ, {}, clear=True):
            expected = (fixture_host.ROOT / '.bazelversion').read_text().strip()
            self.assertEqual(fixture_host.bazel_environment()['USE_BAZEL_VERSION'], expected)
            self.assertEqual(fixture_host.bazel_environment(USE_BAZEL_VERSION='')['USE_BAZEL_VERSION'], expected)
            self.assertEqual(fixture_host.bazel_environment(USE_BAZEL_VERSION='8.8.0')['USE_BAZEL_VERSION'], '8.8.0')
        with patch.dict(os.environ, {'USE_BAZEL_VERSION': '9.3.3'}, clear=True):
            self.assertEqual(fixture_host.bazel_environment()['USE_BAZEL_VERSION'], '9.3.3')

    def test_ordinary_fixture_sdk_supports_native_windows_architectures(self):
        with patch.object(fixture_host.platform, 'system', return_value='Windows'), patch.object(fixture_host.platform, 'machine') as machine:
            for architecture, platform in [('AMD64', 'win-x64'), ('ARM64', 'win-arm64')]:
                machine.return_value = architecture
                self.assertIn('platforms=["' + platform + '"]', fixture_host.sdk_declarations(version='11.0.100'))
            machine.return_value = 'unknown'
            with self.assertRaisesRegex(ValueError, 'Unsupported fixture SDK platform'):
                fixture_host.sdk_declarations()


class DesktopHarnessTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix='desktop-harness-')
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)

    def test_digest_and_relative_validation(self):
        sample = self.root / 'sample.bin'
        sample.write_bytes(b'hello-desktop')
        self.assertEqual(harness.digest(sample), hashlib.sha256(b'hello-desktop').hexdigest())
        self.assertEqual(fixture_host.digest(sample), hashlib.sha256(b'hello-desktop').hexdigest())
        large = self.root / 'large.bin'
        payload = b'0123456789abcdef' * 100000
        large.write_bytes(payload)
        self.assertEqual(fixture_host.digest(large), hashlib.sha256(payload).hexdigest())
        empty = self.root / 'empty.bin'
        empty.write_bytes(b'')
        self.assertEqual(fixture_host.digest(empty), hashlib.sha256(b'').hexdigest())
        self.assertEqual(str(harness.relative('ref/Foo.dll')), 'ref/Foo.dll')
        for bad in ['', '/abs', 'a\\b', 'C:/x', '../up', 'a/./b', 'a//b']:
            with self.assertRaises(ValueError, msg=bad):
                harness.relative(bad)

    def test_copy_runtime_makes_readonly_tree_writable(self):
        src = self.root / 'ro'
        src.mkdir()
        payload = src / 'Foo.dll'
        payload.write_bytes(b'payload')
        payload.chmod(0o444)
        dst = self.root / 'rw'
        harness.copy_runtime(src, dst)
        copied = dst / 'Foo.dll'
        self.assertEqual(copied.read_bytes(), b'payload')
        copied.unlink()
        self.assertFalse(copied.exists())

    def test_sdk_version_and_python_pins_read_repo_files(self):
        fake = self.root / 'rules'
        fake.mkdir()
        (fake / 'global.json').write_text(json.dumps({'sdk': {'version': '11.0.999'}}), encoding='utf-8')
        (fake / 'MODULE.bazel').write_text(
            'bazel_dep(name = "rules_python", version = "2.1.0")\n'
            'python.toolchain(python_version = "3.15")\n',
            encoding='utf-8',
        )
        self.assertEqual(harness.sdk_version(fake), '11.0.999')
        self.assertEqual(harness.python_pins(fake), ('2.1.0', '3.15'))

    def test_windows_inventory_enforces_root_digest_and_unique_paths(self):
        header = 'Algorithm,Hash,Path\n'
        row = 'SHA256,' + 'A' * 64 + ',D:/d11/src/File.dll\n'
        def parse(rows):
            return harness.inventory(header + rows, 'D:/d11/src')

        self.assertEqual({'file.dll': dict(path='File.dll', sha256='a' * 64)}, parse(row))
        for duplicate in [row, row.lower().replace('a' * 64, 'f' * 64)]:
            with self.assertRaisesRegex(ValueError, 'Duplicate or case-colliding'):
                parse(row + duplicate)
        for path in ['D:/other/file.dll', 'D:/d11/src/../outside.dll', 'D:/d11/src/ref//file.dll']:
            with self.subTest(path=path), self.assertRaises(ValueError):
                parse(row.replace('D:/d11/src/File.dll', path))
        with self.assertRaisesRegex(ValueError, 'Expected SHA256'):
            parse(row.replace('A' * 64, 'not-a-hash'))

    def test_iter_and_read_execution_log(self):
        empty = self.root / 'empty.json'
        empty.write_text('', encoding='utf-8')
        self.assertEqual(list(fixture_host.iter_execution_log(empty)), [])
        self.assertEqual(fixture_host.read_execution_log(empty), [])

        whitespace = self.root / 'ws.json'
        whitespace.write_text('   \n\t\r\n  ', encoding='utf-8')
        self.assertEqual(list(fixture_host.iter_execution_log(whitespace)), [])

        multi = self.root / 'multi.json'
        expected = [
            {'mnemonic': 'MSBuildGraph', 'cacheHit': False},
            {'mnemonic': 'TestRunner', 'cacheHit': True, 'nested': {'list': [1, 2]}},
            {'mnemonic': 'Genrule', 'text': 'a}b{c'},
        ]
        multi.write_text(
            '  ' + json.dumps(expected[0]) + json.dumps(expected[1]) + '\n\n\t' + json.dumps(expected[2]) + ' \n',
            encoding='utf-8',
        )
        self.assertEqual(list(fixture_host.iter_execution_log(multi)), expected)
        self.assertEqual(fixture_host.read_execution_log(multi), expected)

        invalid = self.root / 'invalid.json'
        invalid.write_text('{"mnemonic": "MSBuildGraph"}\n{broken', encoding='utf-8')
        stream = fixture_host.iter_execution_log(invalid)
        self.assertEqual(next(stream), {'mnemonic': 'MSBuildGraph'})
        with self.assertRaises(json.JSONDecodeError):
            next(stream)
        with self.assertRaises(json.JSONDecodeError):
            fixture_host.read_execution_log(invalid)

    def test_bazel_workspace_logs_receipts_traces_and_never_masks_failure(self):
        workspace = self.root / 'app'
        workspace.mkdir()
        seen = []

        def fake_run(cmd, **kwargs):
            seen.append((cmd, kwargs))
            if 'info' in cmd:
                return subprocess.CompletedProcess(cmd, 0, stdout=b'/tmp/out/bin\n', stderr=b'WARNING\n')
            if 'shutdown' in cmd:
                return subprocess.CompletedProcess(cmd, 1, stdout=b'shutdown err', stderr=b'')
            if any('fail-step' in arg for arg in cmd):
                return subprocess.CompletedProcess(cmd, 2, stdout=b'boom', stderr=b'')
            return subprocess.CompletedProcess(cmd, 0, stdout=b'ok', stderr=b'')

        with patch.object(fixture_host, 'bazel_startup', side_effect=lambda *a: ['bazel', *a]), \
                patch.object(fixture_host, 'bazel_environment', return_value={'ENV': '1'}), \
                patch.object(fixture_host.subprocess, 'run', side_effect=fake_run):
            with self.assertRaisesRegex(RuntimeError, 'fail-step'):
                with harness.BazelWorkspace(workspace, self.root / 'base', flags=['--jobs=2']) as ws:
                    ws.bazel('sync', 'run', '//:sync', '--', '--verify', execution_log=ws.log_dir / 'sync.execution.json')
                    ws.bazel('sync-check', 'run', '//:sync', extra=['--', '--check'])
                    self.assertEqual(ws.bazel_bin(), Path('/tmp/out/bin'))
                    ws.bazel('fail-step', 'build', '//:fail-step')

        self.assertTrue(any('--execution_log_json_file=' + str(workspace.resolve() / 'sync.execution.json') in cmd for cmd, _ in seen))
        sync_cmd = seen[0][0]
        self.assertEqual(sync_cmd[sync_cmd.index('--'):], ['--', '--verify'])
        check_cmd = [cmd for cmd, _ in seen if '--check' in cmd][0]
        self.assertLess(check_cmd.index('--jobs=2'), check_cmd.index('--'))
        shutdown_cmd = [cmd for cmd, _ in seen if 'shutdown' in cmd][-1]
        self.assertNotIn('--jobs=2', shutdown_cmd)
        receipts = json.loads((workspace / 'receipts.json').read_text(encoding='utf-8'))
        self.assertEqual([item['name'] for item in receipts], ['sync', 'sync-check', 'bin', 'fail-step', 'shutdown'])
        self.assertEqual(receipts[-1]['exitCode'], 1)


if __name__ == '__main__':
    unittest.main()
