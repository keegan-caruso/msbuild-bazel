"""Standalone runtime acquisition and nested Bazel invocation controls."""
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import tarfile
import unittest

if os.name == 'nt':
    raise unittest.SkipTest('Linux source-runtime actions and fcntl locks require POSIX')
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'scripts'))
from source_runtime.common import selected_bazel_version, validate_bazel_version
from source_runtime.recipes import read_recipe
from source_runtime.state import stage_source, digest, locked_state, save
from source_runtime.validation import bazel_cache_read_only
from source_runtime import apple, native, common, acquisition


class SourceRuntimeSetupTests(unittest.TestCase):
    def test_direct_bazel_commands_pin_foreign_workspaces_and_batch_once(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary).resolve()
            binary = root / 'selected bazel'
            binary.write_text('#!/usr/bin/env python3\nimport json,os,sys\nprint(json.dumps([os.environ["USE_BAZEL_VERSION"],*sys.argv[1:]]))\n')
            binary.chmod(0o755)
            (root / '.bazelversion').write_text('foreign-version')
            expected = (ROOT / '.bazelversion').read_text().strip()
            for mode, arguments, prefix in [('server', ['query', '//...'], []), ('batch', ['query', '//...'], ['--batch']),
                    ('batch', ['--batch', 'query', '//...'], []), ('batch', ['--version'], []),
                    ('batch', ['run', '//:app', '--', '--batch'], ['--batch'])]:
                with self.subTest(mode=mode, arguments=arguments):
                    env = dict(os.environ, RULES_MSBUILD_BAZEL=str(binary), RULES_MSBUILD_BAZEL_MODE=mode, USE_BAZEL_VERSION='')
                    command = common.bazel_command(arguments, env)
                    self.assertEqual(json.loads(subprocess.check_output(command, cwd=root, env=env, text=True)),
                                     [expected, *prefix, *arguments])
                    self.assertEqual(env.get('BAZELISK_HOME'), os.environ.get('BAZELISK_HOME'))
            env = dict(RULES_MSBUILD_BAZEL=str(binary), RULES_MSBUILD_BAZEL_MODE='unknown')
            with self.assertRaisesRegex(ValueError, 'batch or server'):
                common.bazel_command(['query'], env)

    def test_container_tools_follow_frozen_platform_pins_outside_build_context(self):
        manifest = json.loads((ROOT / 'scripts/toolchains.json').read_text())
        for architecture in ['arm64', 'amd64']:
            for with_dotnet in [True, False]:
                with self.subTest(architecture=architecture, with_dotnet=with_dotnet), tempfile.TemporaryDirectory() as temporary:
                    root = Path(temporary); context = root / 'image'; artifacts = root / 'verified'; artifacts.mkdir()
                    for name in ['bazelisk', 'dotnet.tar.gz']:
                        (artifacts / name).write_bytes(('verified ' + name).encode())
                    def acquire(base, pins):
                        self.assertFalse(base.is_relative_to(context))
                        platform = 'linux-arm64' if architecture == 'arm64' else None
                        for name, pin in pins.items():
                            key = 'bazelisk' if name == 'bazelisk' else 'dotnet'
                            self.assertEqual(pin, manifest[key]['platforms'][platform] if platform else manifest[key])
                        return {name: artifacts / name for name in pins}
                    with patch.object(acquisition, 'acquire_archives', side_effect=acquire) as acquire_mock:
                        acquisition.stage_container_tools(context, manifest, architecture, with_dotnet=with_dotnet)
                    self.assertFalse(acquire_mock.call_args.args[0].exists())
                    self.assertEqual((context / 'bazelisk').read_bytes(), b'verified bazelisk')
                    self.assertEqual((context / 'bazelisk').stat().st_mode & 0o777, 0o755)
                    self.assertEqual((context / 'dotnet.tar.gz').exists(), with_dotnet)
                    self.assertEqual(set(p.name for p in context.iterdir()), {'bazelisk', 'dotnet.tar.gz'} if with_dotnet else {'bazelisk'})
        with tempfile.TemporaryDirectory() as temporary:
            with self.assertRaisesRegex(ValueError, 'Unsupported container architecture'):
                acquisition.stage_container_tools(Path(temporary), manifest, 'x64')

    def test_native_snapshot_keeps_the_catalog_digest(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            package = next(item for item in native.load_catalog('arm64')['packages'] if item['name'] == 'uuid-dev')
            save(root / 'inputs.json', dict(source=dict(urls=['file:///source'], sha256='a' * 64,
                                                        commit='b' * 40), packages=[package]))
            native.declare_inputs(root, root)
            declaration = next(line for line in (root / 'MODULE.bazel').read_text().splitlines()
                               if line.startswith('http_file(name="runtime_tool_uuid_dev"'))
            snapshot = package['url'].replace('archive.ubuntu.com/ubuntu/', 'snapshot.ubuntu.com/ubuntu/20261115T000000Z/')
            self.assertIn('urls=' + json.dumps([package['url'], snapshot]), declaration)
            self.assertIn('sha256=' + json.dumps(package['sha256']), declaration)

    def test_bazel_read_only_wrapper_and_saved_identity(self):
        self.assertFalse(bazel_cache_read_only({}))
        self.assertTrue(bazel_cache_read_only({'bazelCacheReadOnly': True}))
        with self.assertRaisesRegex(ValueError, 'policy changed'):
            bazel_cache_read_only({}, True)
        with self.assertRaisesRegex(ValueError, 'policy changed'):
            bazel_cache_read_only({'bazelCacheReadOnly': True}, False)

    def test_bazel_selection_and_resume_identity(self):
        with patch.dict(os.environ, {}, clear=True):
            self.assertEqual(selected_bazel_version(), (ROOT/'.bazelversion').read_text().strip())
        with patch.dict(os.environ, {'USE_BAZEL_VERSION': 'experimental'}):
            self.assertEqual(selected_bazel_version(), 'experimental')
            validate_bazel_version({'bazelVersion': 'experimental'})
            with self.assertRaisesRegex(ValueError, 'Bazel version changed'):
                validate_bazel_version({'bazelVersion': 'old'})
            with self.assertRaisesRegex(ValueError, 'Bazel version changed'):
                validate_bazel_version({})

    def test_recipe_matches_bootstrap_pins(self):
        recipe = read_recipe()
        pins = json.loads((ROOT / 'scripts/toolchains.json').read_text())
        self.assertEqual(recipe['sdk']['version'], pins['dotnet']['version'])
        self.assertEqual(recipe['source']['revision'], '60629d14374c56f1cb51819049ad1fa529307f8d')

    def test_acquisition_verifies_supplied_and_retained_source(self):
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary)
            source, destination = base/'source', base/'download'
            source.write_bytes(b'pinned source')
            expected = digest(source)
            stage_source(destination, expected, source)
            self.assertEqual(destination.read_bytes(), source.read_bytes())
            # A retained source is checked again, even though no download runs.
            destination.unlink()
            destination.write_bytes(b'corrupt')
            with self.assertRaisesRegex(ValueError, 'Retained download changed'):
                stage_source(destination, expected, source)
            destination.unlink()
            with self.assertRaisesRegex(ValueError, 'Supplied source archive differs'):
                stage_source(destination, '0'*64, source)
            self.assertFalse(destination.exists())

    def test_interrupted_acquisition_cannot_overwrite_the_supplied_inode(self):
        with tempfile.TemporaryDirectory() as temporary:
            base=Path(temporary)
            original=base/'original';original.write_bytes(b'keep original')
            destination=base/'download.tar.gz'
            os.link(original, destination.with_suffix('.partial'))
            supplied=base/'supplied'; supplied.write_bytes(b'new source')
            stage_source(destination,digest(supplied),supplied)
            self.assertEqual(original.read_bytes(),b'keep original')
            self.assertEqual(destination.read_bytes(),b'new source')

    def test_resume_requires_owned_state_and_preserves_unowned_files(self):
        with tempfile.TemporaryDirectory() as temporary:
            base=Path(temporary)
            unowned=base/'unowned';unowned.mkdir()
            sentinel=unowned/'keep';sentinel.write_text('user data')
            with self.assertRaisesRegex(ValueError, 'unowned'), locked_state(unowned, 'linux-source-runtime'):
                self.fail('accepted unrelated output')
            self.assertEqual(sentinel.read_text(), 'user data')
            owned = base / 'owned'
            state = dict(version=1, kind='linux-source-runtime', completed=['tools'])
            with locked_state(owned, 'linux-source-runtime', create=True) as initial:
                self.assertIsNone(initial)
                save(owned / 'setup.json', state)
            with locked_state(owned, 'linux-source-runtime') as resumed:
                self.assertEqual(resumed, state)
            with self.assertRaisesRegex(ValueError, 'another workflow'), locked_state(owned, 'apple-source-runtime'):
                self.fail('accepted another workflow')

    def test_busy_lock_precedes_state_parsing(self):
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary) / 'setup'
            with locked_state(base, 'runtime-demo', create=True):
                (base / 'setup.json').write_text('{')
                with self.assertRaises(BlockingIOError), locked_state(base, 'runtime-demo'):
                    self.fail('concurrent setup acquired lock')

    def test_interrupted_extraction_never_publishes_partial_rules(self):
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary)
            source = base / 'file'
            source.write_text('complete')
            with tarfile.open(base / 'rules.tar', 'w') as archive:
                archive.add(source, arcname='old')
                archive.add(source, arcname='../invalid')
            with self.assertRaisesRegex(ValueError, 'invalid member'):
                apple.freeze_rules(base)
            self.assertFalse((base / 'rules').exists())
            with tarfile.open(base / 'rules.tar', 'w') as archive:
                archive.add(source, arcname='new')
            frozen = apple.freeze_rules(base)
            self.assertFalse((frozen / 'old').exists())
            self.assertEqual((frozen / 'new').read_text(), 'complete')

    def test_stage_source_cross_device_copy_hashes_in_single_pass(self):
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary)
            supplied = base / 'source.tar.gz'
            supplied.write_bytes(b'cross-device payload')
            expected = digest(supplied)
            destination = base / 'dest.tar.gz'
            with patch('source_runtime.state.os.link', side_effect=OSError('EXDEV')):
                stage_source(destination, expected, supplied)
            self.assertEqual(destination.read_bytes(), b'cross-device payload')
            bad_dest = base / 'bad.tar.gz'
            with patch('source_runtime.state.os.link', side_effect=OSError('EXDEV')):
                with self.assertRaisesRegex(ValueError, 'Supplied source archive differs'):
                    stage_source(bad_dest, '0' * 64, supplied)
            self.assertFalse(bad_dest.exists())
            self.assertFalse(bad_dest.with_suffix('.partial').exists())

    def test_unowned_resume_and_auto_resume_never_create_lock(self):
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary)
            unowned = base / 'unowned'
            unowned.mkdir()
            (unowned / 'keep').write_text('user data')
            for create in (False, True):
                with self.subTest(create=create):
                    with self.assertRaisesRegex(ValueError, 'unowned'), locked_state(unowned, 'linux-source-runtime', create=create):
                        self.fail('accepted unowned output')
                    self.assertFalse((unowned / 'setup.lock').exists())
            # Concurrent mkdir FileExistsError falls through cleanly instead of crashing.
            raced = base / 'raced'
            state = dict(version=1, kind='linux-source-runtime', completed=['tools'])
            original_mkdir = Path.mkdir

            def concurrent_mkdir(path, *args, **kwargs):
                if path == raced:
                    original_mkdir(path, *args, **kwargs)
                    save(path / 'setup.json', state)
                    raise FileExistsError(path)
                return original_mkdir(path, *args, **kwargs)

            with patch.object(Path, 'mkdir', autospec=True, side_effect=concurrent_mkdir):
                with locked_state(raced, 'linux-source-runtime', create=True) as resumed:
                    self.assertEqual(resumed, state)

if __name__ == '__main__':
    unittest.main()
