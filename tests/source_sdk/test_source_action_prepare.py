"""Controls for source SDK qualification's generated Bazel declarations."""
import ast
import hashlib
import io
import threading
from concurrent.futures import ThreadPoolExecutor
from acquire_x64 import download, verify
import json
import os
from pathlib import Path
import subprocess
import tempfile
import tarfile
import unittest
from unittest.mock import patch
import source_action_prepare

from source_action_prepare import platform_configuration, validate_bootstrap_host, write_bazel_files
from types import SimpleNamespace


def declared_targets(workspace):
    targets = {}
    def rule(name):
        def record(**attributes):
            target = attributes.pop('name')
            targets[target] = dict(rule=name, **attributes)
        return record
    names = ['source_sdk', 'sdk_components', 'sdk_layout', 'sdk_zstd', 'sdk_runtime',
             'stripped_runtime', 'msbuild_sdk', 'msbuild_graph_runner', 'msbuild_graph', 'msbuild_graph_test']
    scope = {name: rule(name) for name in names}
    scope['native'] = SimpleNamespace(filegroup=rule('filegroup'))
    for name in ['sdk_declarations.bzl', 'BUILD.bazel']:
        tree = ast.parse((workspace / name).read_text(), filename=name)
        tree.body = [node for node in tree.body if not (isinstance(node, ast.Expr)
                     and isinstance(node.value, ast.Call) and getattr(node.value.func, 'id', '') == 'load')]
        exec(compile(tree, name, 'exec'), scope)
    return targets


class SourceActionTemplatesTests(unittest.TestCase):
    def test_generated_bazel_files_parse_and_keep_declared_inputs(self):
        with tempfile.TemporaryDirectory() as temporary:
            workspace = Path(temporary)
            rules = workspace / 'rules path "quoted"'
            write_bazel_files(workspace, rules)
            module = (workspace / 'MODULE.bazel').read_text()
            build = (workspace / 'BUILD.bazel').read_text()
            # These templates use the Python-compatible subset of Starlark.
            ast.parse(module, filename='MODULE.bazel')
            ast.parse(build, filename='BUILD.bazel')
            self.assertIn('path=' + json.dumps(str(rules)), module)
            self.assertIn('version="10.0.400"', module)
            targets = declared_targets(workspace)
            for key, value in {'sources': 'sources.tar', 'bootstrap': 'bootstrap.tar', 'native_tools': 'native.tar',
                               'driver_sdk': '@controller//:sdk_host', 'driver_project': 'Driver.csproj',
                               'driver_source': 'Driver.cs', 'sandbox': 'bwrap'}.items():
                self.assertEqual(targets['sdk'][key], value)
            self.assertEqual(targets['smoke']['graph'], ':graph')
            self.assertEqual(targets['driver']['output_group'], 'driver')
            self.assertEqual(targets['evidence']['output_group'], 'evidence')
            buildifier = os.environ.get('BUILDIFIER')
            if buildifier:
                for name in ('MODULE.bazel', 'BUILD.bazel'):
                    subprocess.run([buildifier, '-mode=fix', str(workspace / name)],
                                   stdout=subprocess.DEVNULL, check=True)

    def test_bootstrap_inventory_ignores_metadata_and_rejects_changed_members(self):
        with tempfile.TemporaryDirectory() as temporary:
            archive = Path(temporary) / 'bootstrap.tar.gz'
            def write(body, timestamp):
                with tarfile.open(archive, 'w:gz') as output:
                    entry = tarfile.TarInfo('package.nupkg')
                    entry.size, entry.mtime = len(body), timestamp
                    output.addfile(entry, io.BytesIO(body))
            write(b'original', 0)
            expected = source_action_prepare.bootstrap_inventory_digest(archive)
            write(b'original', 100)
            self.assertEqual(source_action_prepare.bootstrap_inventory_digest(archive), expected)
            write(b'changed!', 100)
            self.assertNotEqual(source_action_prepare.bootstrap_inventory_digest(archive), expected)

    def test_net11_pin_selects_product_and_release_identity(self):
        pin = json.loads((Path(source_action_prepare.__file__).parents[2] / 'msbuild/source_sdk/pin-linux-arm64-11.json').read_text())
        with tempfile.TemporaryDirectory() as temporary:
            workspace = Path(temporary)
            write_bazel_files(workspace, Path('/rules'), pin=pin)
            targets = declared_targets(workspace)
            self.assertEqual(targets['produced']['sdk_version'], '11.0.100')
            self.assertEqual(targets['produced']['runtime_version'], '11.0.0')
            self.assertIn('App.csproj|net11.0', targets['graph']['project_outputs'])
            self.assertEqual(targets['smoke']['runtime_host'], ':stripped_console_runtime')
            self.assertEqual(targets['stripped_console_runtime']['runtime'], ':console_runtime')
            self.assertTrue(targets['layout']['split_frameworks'])
            self.assertEqual(targets['core_files']['output_group'], 'core_runtime')
            self.assertEqual(targets['managed_layout']['output_group'], 'managed')
            self.assertEqual(targets['produced']['files'], [':layout'])
            self.assertEqual(targets['produced_managed']['files'], [':managed_layout'])
            self.assertTrue(targets['produced_managed']['share_native_runtime'])
            self.assertIn('"//:produced_managed_registered","//:produced_managed_native_runtime_registered",'
                          '"//:produced_runtime_registered"', (workspace / 'MODULE.bazel').read_text())
            self.assertEqual(targets['layout']['native_aot_packs'], [
                'Microsoft.NETCore.App.Runtime.NativeAOT.ubuntu.26.04-arm64',
                'runtime.ubuntu.26.04-arm64.Microsoft.DotNet.ILCompiler'])
            write_bazel_files(workspace, Path('/rules'), 'x64', pin=pin)
            self.assertNotIn('stripped_console_runtime', declared_targets(workspace))
        script = source_action_prepare.build_script(pin=pin)
        self.assertIn('--official-build-id 20261029.18', script)
        self.assertIn('--source-version 297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f', script)
        self.assertNotIn('patch -p1', script)
        self.assertIn('export TAR_OPTIONS=--no-same-owner', script)
        subprocess.run(['bash', '-n'], input=script, text=True, check=True)

    def test_managed_extraction_keeps_full_sdk_available(self):
        pin = json.loads((Path(source_action_prepare.__file__).parents[2] / 'msbuild/source_sdk/pin-linux-arm64-11.json').read_text())
        with tempfile.TemporaryDirectory() as temporary:
            workspace = Path(temporary)
            with self.assertRaisesRegex(ValueError, 'ARM64 SDK 11'):
                write_bazel_files(workspace, Path('/rules'), managed_only=True)
            write_bazel_files(workspace, Path('/rules'), pin=pin, managed_only=True, zstd=True)
            targets = declared_targets(workspace)
            self.assertTrue(targets['layout']['managed_only'])
            self.assertEqual(targets['managed_layout']['srcs'], [':layout'])
            self.assertEqual(targets['produced_managed']['dotnet'], ':dotnet')
            self.assertEqual(targets['produced']['dotnet'], ':full_dotnet')
            self.assertEqual(targets['produced']['files'], [':full_layout'])
            self.assertEqual(targets['full_layout']['archive'], ':sdk')
            self.assertNotIn('managed_only', targets['full_layout'])
            self.assertNotIn('managed_only', targets['layout_zstd'])

    def test_legacy_pin_still_supports_both_native_preparations(self):
        here = Path(source_action_prepare.__file__).parent
        legacy = json.loads((here / 'pin.json').read_text())
        release = json.loads((here.parents[1] / 'msbuild/source_sdk/pin-linux-arm64-11.json').read_text())
        for architecture in ['arm64', 'x64']:
            source_action_prepare.validate_pin_architecture(legacy, architecture)
        source_action_prepare.validate_pin_architecture(release, 'arm64')
        with self.assertRaisesRegex(ValueError, 'pin architecture mismatch'):
            source_action_prepare.validate_pin_architecture(release, 'x64')

    def test_arm64_release_pin_rejects_x64_preparation(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            native = root / 'native.tar'
            native.write_bytes(b'fixture')
            digest = hashlib.sha256(b'fixture').hexdigest()
            args = ['prepare', str(root / 'source.tar.gz'), str(root / 'baseline'), str(root / 'out'),
                    '--architecture=x64', '--pin=' + str((Path(source_action_prepare.__file__).parents[2] / 'msbuild/source_sdk/pin-linux-arm64-11.json')),
                    '--native-tools=' + str(native), '--native-tools-sha256=' + digest,
                    '--sandbox=' + str(native), '--sandbox-sha256=' + digest]
            with patch.object(source_action_prepare.platform, 'system', return_value='Linux'), \
                    patch.object(source_action_prepare.platform, 'machine', return_value='x86_64'), \
                    patch('sys.argv', args):
                with self.assertRaisesRegex(ValueError, 'pin architecture mismatch'):
                    source_action_prepare.main()
            self.assertFalse((root / 'out').exists())

    def test_x64_requires_verified_declared_root_before_preparing_outputs(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            archive = root / 'native.tar'
            archive.write_bytes(b'changed')
            output = root / 'action'
            positional = ['source_action_prepare', str(root / 'source.tar.gz'), str(root / 'vmr'), str(output)]
            cases = [(['--architecture=x64'], 'requires declared native tools'),
                     (['--architecture=x64', '--native-tools=' + str(archive),
                       '--native-tools-sha256=' + '0' * 64], 'matching SHA256')]
            for options, message in cases:
                with patch.object(source_action_prepare.platform, 'system', return_value='Linux'), \
                        patch.object(source_action_prepare.platform, 'machine', return_value='x86_64'), \
                        patch('sys.argv', positional + options):
                    with self.assertRaisesRegex(ValueError, message):
                        source_action_prepare.main()
                self.assertFalse(output.exists())

    def test_identical_concurrent_downloads_publish_once_and_preserve_stale_partials(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            destination = root / 'sdk.tar.gz'
            stale = root / 'sdk.tar.gz.partial'
            stale.write_bytes(b'other run')
            pin = {'bytes': 8, 'sha256': hashlib.sha256(b'original').hexdigest(), 'url': 'https://fixture.invalid/sdk'}
            barrier = threading.Barrier(2)
            def response(*args, **kwargs):
                barrier.wait(timeout=5)
                return io.BytesIO(b'original')
            with patch('acquire_x64.urllib.request.urlopen', side_effect=response), ThreadPoolExecutor(2) as pool:
                results = [pool.submit(download, destination, pin) for _ in range(2)]
                for result in results:
                    result.result(timeout=10)
            self.assertEqual(destination.read_bytes(), b'original')
            self.assertEqual(stale.read_bytes(), b'other run')
            self.assertEqual(set(root.iterdir()), {destination, stale})
            destination.write_bytes(b'corrupt!')
            with self.assertRaisesRegex(ValueError, 'identity mismatch'):
                download(destination, pin)
            self.assertEqual(destination.read_bytes(), b'corrupt!')

    def test_build_script_passes_selected_architecture_to_native_boundary(self):
        for architecture in ['arm64', 'x64']:
            with patch.object(source_action_prepare, 'build_prefix', return_value='# native boundary\n') as prefix:
                script = source_action_prepare.build_script(architecture)
                prefix.assert_called_once_with(architecture)
                self.assertTrue(script.startswith('# native boundary\n'))
                self.assertIn('--arch ' + architecture + ' --official-build-id', script)

    def test_evidence_modes_and_failure_diagnostics(self):
        compact = source_action_prepare.build_script()
        full = source_action_prepare.build_script(full_diagnostics=True)
        self.assertEqual(compact.split("    mkdir evidence")[0],
                         full.split("    tar --sort=name")[0])
        self.assertIn("tail -120 build.log", compact)
        self.assertIn('grep -R -m2 "error NU"', compact)
        self.assertIn("tail -100 preparation.log", compact)
        self.assertIn("sdk-info.txt artifacts/log", full)
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / 'preparation.log').write_bytes(b'p' * 100000)
            (root / 'build.log').write_bytes(b'b' * 200000)
            (root / 'build.time').write_text('time')
            (root / 'sdk-info.txt').write_text('sdk')
            # Execute the generated compact collection commands before GNU tar.
            commands = compact.split('    mkdir evidence\n', 1)[1].split('    tar --sort=name', 1)[0]
            subprocess.run(['bash', '-c', 'mkdir evidence\n' + commands], cwd=root, check=True)
            self.assertEqual((root / 'evidence/preparation.log').read_bytes(), b'p' * 65536)
            self.assertEqual((root / 'evidence/build.log').read_bytes(), b'b' * 65536)
            self.assertEqual((root / 'evidence/build.time').read_text(), 'time')
            self.assertEqual((root / 'evidence/sdk-info.txt').read_text(), 'sdk')
        subprocess.run(['bash', '-n'], input=full, text=True, check=True)

    def test_default_module_identity_and_graph_contract_remain_stable(self):
        with tempfile.TemporaryDirectory() as temporary:
            workspace = Path(temporary)
            write_bazel_files(workspace, Path('/rules'))
            self.assertEqual(hashlib.sha256((workspace / 'MODULE.bazel').read_bytes()).hexdigest(),
                             'e8e2a25e615539c65d17621e854db881f8f037dcd27cf005f044f97898aaaf66')
            targets = declared_targets(workspace)
            self.assertEqual(targets['graph'], dict(rule='msbuild_graph', runner=':runner', contract='app-contract.json',
                             srcs=['App.csproj', 'App.cs'], project_outputs={'App.csproj|net10.0': ['bin/Release/net10.0', 'App.dll', 'Exe']}))
            self.assertEqual(targets['produced']['runtime_identifier'], 'linux-arm64')

    def test_acquired_bootstrap_rejects_changed_bytes(self):
        with tempfile.TemporaryDirectory() as temporary:
            archive = Path(temporary) / 'sdk.tar.gz'
            archive.write_bytes(b'original')
            pin = {'bytes': 8, 'sha256': hashlib.sha256(b'original').hexdigest()}
            verify(archive, pin)
            archive.write_bytes(b'corrupt!')
            with self.assertRaisesRegex(ValueError, 'identity mismatch'):
                verify(archive, pin)

    def test_bootstrap_elf_must_match_selected_architecture(self):
        with tempfile.TemporaryDirectory() as temporary:
            host = Path(temporary) / 'dotnet'
            for architecture, machine in [('arm64', 183), ('x64', 62)]:
                host.write_bytes(b'\x7fELF\x02\x01' + b'\0' * 12 + machine.to_bytes(2, 'little'))
                validate_bootstrap_host(host, architecture)
                with self.assertRaises(ValueError):
                    validate_bootstrap_host(host, 'x64' if architecture == 'arm64' else 'arm64')

    def test_x64_declarations_select_native_platform(self):
        with tempfile.TemporaryDirectory() as temporary:
            workspace = Path(temporary)
            write_bazel_files(workspace, workspace / 'rules', 'x64', system_bwrap=True)
            module = (workspace / 'MODULE.bazel').read_text()
            build = (workspace / 'BUILD.bazel').read_text()
            ast.parse(module)
            ast.parse(build)
            self.assertIn('dotnet.sdk(name="controller",version="10.0.400",platforms=["linux-x64"]', module)
            self.assertIn('sdk-10.0.400.metadata.json', module)
            targets = declared_targets(workspace)
            self.assertIn('@platforms//cpu:x86_64', targets['sdk']['exec_compatible_with'])
            self.assertTrue(targets['sdk']['system_bwrap'])
            self.assertEqual(targets['produced']['runtime_identifier'], 'linux-x64')
            self.assertNotIn('arm64', module + build)
        with self.assertRaises(ValueError):
            platform_configuration('amd64')


if __name__ == '__main__':
    unittest.main()
