"""Execute emitted bootstrap commands with a recording SDK host.

Windows path conversion is exercised with shell shims; native execution remains
part of Windows qualification rather than a claim made by these portable tests.
"""
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]


MANIFEST = ROOT / 'tests/analysis/sdk_commands.json'
if not MANIFEST.exists():
    MANIFEST = ROOT / 'bazel-bin/tests/analysis/sdk_commands.json'
COMMANDS = json.loads(MANIFEST.read_text())


class BootstrapPaths(unittest.TestCase):
    def bootstrap(self, windows, path_map):
        name = ('windows_' if windows else '') + ('mapped_bootstrap' if path_map else 'private_bootstrap')
        command = COMMANDS[name]
        action_env = COMMANDS['bootstrap_env'][name]
        with tempfile.TemporaryDirectory(prefix='sdk-bootstrap-') as temporary:
            folder = Path(temporary).resolve()
            dotnet = folder / 'SDK with spaces/dotnet.exe'
            dotnet.parent.mkdir()
            dotnet.write_text('''#!/usr/bin/env python3
import json,os,sys
from pathlib import Path
home=os.environ['DOTNET_CLI_HOME'].removeprefix('C:/mapped')
Path(os.environ['RECEIPT']).write_text(json.dumps({'args':sys.argv[1:],'env':dict(os.environ),'restoreConfig':Path(home,'NuGet.Config').read_text()}))
''')
            dotnet.chmod(0o755)
            project = 'repository with spaces/tools/Tool/Tool.csproj'
            args = [str(dotnet.relative_to(folder)), project, 'output with spaces']
            prefix = ''
            if windows:
                prefix = '''cygpath() { test "$1" = -am; printf 'C:/mapped%s\\n' "$2"; }
'''
            receipt = folder / 'receipt.json'
            self.assertNotIn('uname', command)
            self.assertEqual(action_env['rules_msbuild_platform'], 'windows' if windows else 'posix')
            environment = dict(os.environ, RECEIPT=str(receipt), **action_env)
            environment['PROGRAMFILES(X86)'] = '/ambient/programfiles-x86'
            environment.pop('MSYS2_ARG_CONV_EXCL', None)
            subprocess.run(['bash', '-c', prefix + command, '--', *args],
                           cwd=folder, env=environment, check=True, capture_output=True, text=True, timeout=30)
            data = json.loads(receipt.read_text())
            native_prefix = 'C:/mapped' if windows else ''
            arguments = data['args']
            self.assertEqual(arguments[:2], ['build', native_prefix + str(folder / project)])
            self.assertEqual(arguments[arguments.index('-o') + 1], native_prefix + str(folder / 'output with spaces'))
            self.assertEqual(data['env']['DOTNET_ROOT'], native_prefix + str(dotnet.parent))
            scratch = data['env']['DOTNET_CLI_HOME']
            self.assertTrue(scratch.startswith(native_prefix + '/'), scratch)
            self.assertIn('-p:BaseIntermediateOutputPath=' + scratch + '/obj/', arguments)
            self.assertIn('-p:RestoreSources=' + scratch + '/empty', arguments)
            self.assertIn('-p:RestoreConfigFile=' + scratch + '/NuGet.Config', arguments)
            config = ET.fromstring(data['restoreConfig'])
            self.assertIsNotNone(config.find('packageSources/clear'))
            self.assertIsNotNone(config.find('fallbackPackageFolders/clear'))
            if windows:
                self.assertEqual(data['env']['MSYS2_ARG_CONV_EXCL'], '*')
                self.assertEqual(data['env']['USERPROFILE'], scratch)
                self.assertEqual(data['env']['APPDATA'], scratch + '/appdata')
                self.assertEqual(data['env']['LOCALAPPDATA'], scratch + '/localappdata')
                self.assertEqual(data['env']['PROGRAMFILES'], scratch + '/programfiles')
                self.assertEqual(data['env']['PROGRAMFILES(X86)'], scratch + '/programfiles-x86')
                self.assertEqual(data['env']['NUGET_PACKAGES'], scratch + '/packages')
                for name in ['TEMP', 'TMP', 'SystemTemp']:
                    self.assertEqual(data['env'][name], scratch)
            for key, expected in COMMANDS['environment'].items():
                self.assertEqual(data['env'][key], expected)
            if path_map:
                self.assertIn('-p:PathMap=' + native_prefix + str(folder / 'repository with spaces') +
                              '=/_/rules_msbuild%2C' + scratch + '=/_/bootstrap', arguments)
            else:
                self.assertEqual(data['env']['HOME'], scratch)
                self.assertEqual(data['env']['NUGET_PACKAGES'], scratch + '/packages')

    def test_unix_paths_and_spaces(self):
        for path_map in [False, True]:
            with self.subTest(path_map=path_map):
                self.bootstrap(False, path_map)

    def test_windows_native_paths_and_spaces(self):
        for path_map in [False, True]:
            with self.subTest(path_map=path_map):
                self.bootstrap(True, path_map)

    def test_all_launch_paths_declare_canonical_isolated_env(self):
        defaults = COMMANDS['environment']
        sandbox = (ROOT / 'msbuild/graph-sandbox.sh').read_text()
        for key, value in defaults.items():
            self.assertIn(f"'{key}={value}'", sandbox)
        for rel in ['msbuild/private/graph_execution.bzl', 'msbuild/private/sdk_bootstrap.bzl', 'msbuild/private/sync_preparation.bzl']:
            text = (ROOT / rel).read_text()
            self.assertIn('DOTNET_ISOLATED_ENV', text, rel)
            self.assertIn('shell_env_exports', text, rel)
        self.assertIn('PROGRAMFILES(X86)=', (ROOT / 'msbuild/private/defaults.bzl').read_text())
        self.assertIn('windows_dotnet_shell_prelude', (ROOT / 'msbuild/private/graph_execution.bzl').read_text())


class RuntimeResponseFiles(unittest.TestCase):
    def test_sdk_runtime_declares_multiline_param_file_options(self):
        text = (ROOT / 'msbuild/private/sdk_bootstrap.bzl').read_text()
        self.assertIn('args.set_param_file_format("multiline")', text)
        self.assertIn('args.use_param_file("%s", use_always = True)', text)

    def test_lf_and_crlf_preserve_spaced_paths(self):
        for newline in ['\n', '\r\n']:
            with self.subTest(newline=repr(newline)), tempfile.TemporaryDirectory(prefix='sdk-copy-') as temporary:
                folder = Path(temporary)
                sdk = 'SDK with spaces'
                files = [sdk + '/dotnet.exe', sdk + '/sdk/11.0.100/space directory/reference file.dll']
                for file in files:
                    path = folder / file
                    path.parent.mkdir(parents=True, exist_ok=True)
                    path.write_text(file)
                params = folder / 'copy response file.params'
                params.write_bytes((newline.join([sdk, 'host.runtime', *files]) + newline).encode())
                subprocess.run(['bash', '-c', COMMANDS['runtime'], '--', str(params)], cwd=folder,
                               check=True, capture_output=True, text=True, timeout=30)
                for file in files:
                    relative = file[len(sdk) + 1:]
                    self.assertEqual((folder / 'host.runtime' / relative).read_text(), file)


if __name__ == '__main__':
    unittest.main()
