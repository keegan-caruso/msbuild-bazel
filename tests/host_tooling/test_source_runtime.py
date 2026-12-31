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
from source_runtime import apple, native, common, containers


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

    def test_apple_worker_uses_locked_oci_image(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            frozen = root / 'rules'
            frozen.mkdir()
            tag = 'runtime:fixture'
            image = dict(configuration=dict(name=tag, descriptor=dict(digest='sha256:' + 'a' * 64)))
            with patch.object(common, 'selected_bazelisk', return_value=Path('/chosen/bazelisk')), \
                 patch.object(containers, 'run') as run, \
                 patch.object(subprocess, 'check_output', return_value=json.dumps([image])) as inspect:
                reference = containers.build_image(root, tag, 'image.log')
            self.assertEqual(run.call_args.args[0], ['bash', frozen / 'scripts/build-apple-container-image.sh'])
            self.assertEqual(run.call_args.kwargs['env']['RULES_MSBUILD_BAZELISK'], '/chosen/bazelisk')
            self.assertEqual(run.call_args.kwargs['env']['RULES_MSBUILD_CONTAINER_TAG'], tag)
            inspect.assert_called_once_with(['container', 'image', 'inspect', tag], text=True)
            self.assertEqual(reference, 'runtime@sha256:' + 'a' * 64)

    def test_native_input_preparation_retains_source_guards(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            source = root / 'source.tar'
            source.write_bytes(b'fixture')
            recipe = read_recipe()
            recipe['source']['sha256'] = digest(source)
            output = root / 'prepared'
            with patch.object(native, 'read_recipe', return_value=recipe):
                native.prepare_inputs(output, source)
                inputs = json.loads((output / 'inputs.json').read_text())
                self.assertEqual(inputs['architecture'], 'arm64')
                self.assertEqual(inputs['source']['sha256'], digest(source))
                self.assertEqual(inputs['source']['urls'][0], source.resolve().as_uri())
                with self.assertRaisesRegex(ValueError, 'Unsupported source-runtime architecture'):
                    native.prepare_inputs(root / 'unsupported', source, architecture='x64')
                source.write_bytes(b'changed')
                with self.assertRaisesRegex(ValueError, 'Source archive differs'):
                    native.prepare_inputs(root / 'changed', source)
            self.assertFalse((root / 'unsupported').exists())
            self.assertFalse((root / 'changed').exists())

    def test_native_declarations_pin_the_source_and_worker(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            source = read_recipe()['source']
            save(root / 'inputs.json', dict(source=dict(urls=[source['url']], sha256=source['sha256'],
                                                        commit=source['revision'])))
            identity = native.declare_inputs(root, root)
            declaration = (root / 'MODULE.bazel').read_text()
            self.assertIn('sha256=' + json.dumps(source['sha256']), declaration)
            self.assertNotIn('http_file', declaration)
            self.assertEqual(identity['manifestSha256'], (ROOT / 'msbuild/debian-trixie.sha256').read_text().strip())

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
        self.assertEqual(recipe['source']['revision'], 'e90aefe1c96f1632dd6892fb72fc179ef60d64a6')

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
