"""Keep consumer recovery independent of a verified, retired producer VM."""
import importlib.util
import json
import os
from pathlib import Path
import tempfile
import subprocess
import sys
import unittest

if os.name == 'nt':
    raise unittest.SkipTest('Linux runtime lifecycle and fcntl locks require POSIX')
from types import SimpleNamespace
from unittest.mock import patch

SCRIPT = Path(__file__).resolve().parents[2] / 'scripts/setup-runtime-demo.py'
sys.path.insert(0, str(SCRIPT.parent))
spec = importlib.util.spec_from_file_location('runtime_demo_setup', SCRIPT)
setup = importlib.util.module_from_spec(spec)
spec.loader.exec_module(setup)


class ProducerLifecycle(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        for name in ['rules.tar', 'inputs.tar.gz', 'seed.json']:
            (self.root / name).write_text(name)
        (self.root / 'transfer.json').write_text(json.dumps(dict(inputsSha256=setup.digest(self.root / 'inputs.tar.gz'))))
        self.state = dict(id='owned', producer='producer', image='image@sha256:abcd', ready=True,
            completed=['transfer'], rulesSha256=setup.digest(self.root / 'rules.tar'))
        self.row = dict(configuration=dict(labels={'rules-msbuild.demo': 'owned'},
            image=dict(descriptor=dict(digest='sha256:abcd'))), status=dict(state='stopped'))
        self.inspect = patch.object(setup, 'inspect', return_value=self.row).start()
        self.call = patch.object(setup, 'call').start()
        self.addCleanup(patch.stopall)

    def test_control_script_starts_outside_the_checkout(self):
        setup.stage_control_script(self.root)
        self.assertFalse((self.root / 'source_runtime/common.py').exists())
        subprocess.run([sys.executable, '-E', '-O', 'control.py', '--help'], cwd=self.root,
                       stdout=subprocess.PIPE, check=True)

    def test_provision_verifies_checkpoint_again_when_resuming(self):
        self.state.update(consumer='consumer', cache=None, completed=[], ready=False,
                          options={}, bazelVersion='9.3.3')
        args = SimpleNamespace(image=self.state['image'], cache_url='https://cache', prepared_sha256=None)
        with patch.object(setup.subprocess, 'check_output', return_value=''):
            setup.provision(args, self.root, self.state)
            self.assertEqual(self.state['completed'], ['image', 'producer', 'transfer', 'consumer'])
            config = json.loads((self.root / 'consumer-config.json').read_text())
            self.assertEqual(config['inputsSha256'], setup.digest(self.root / 'inputs.tar.gz'))
            self.state['completed'].pop()
            self.state['ready'] = False
            (self.root / 'inputs.tar.gz').write_text('changed')
            self.call.reset_mock()
            with self.assertRaisesRegex(ValueError, 'checkpoint changed'):
                setup.provision(args, self.root, self.state)
            self.call.assert_not_called()

    def test_demo_config_and_rehearsal_use_native_bazel(self):
        state = dict(self.state, bazelVersion='9.3.3',
            cacheUrl='http://cache', options={'testCache': 'yes'})
        with patch.dict(os.environ, {}, clear=True):
            config = setup.demo_config(state, None)
            self.assertEqual(config['cacheUrl'], 'http://cache')
            script = setup.rehearsal_script(state)
            self.assertIn('$(command -v bazelisk)', script)
            self.assertIn('--print-sdk-root', script)
            self.assertNotIn('/.tools/', script)
            self.assertNotIn('remote_upload_local_results', script)
    def test_rehearsal_resolves_path_bazelisk_and_managed_sdk_from_rules_repo(self):
        rules = self.root / 'rules'; (rules / 'scripts').mkdir(parents=True)
        sdk = self.root / 'SDK with spaces'; sdk.mkdir()
        marker = self.root / 'sdk-query'
        runner = rules / 'tests/graph_build/upstream/runtime_ci_demo.sh'
        runner.parent.mkdir(parents=True)
        runner.write_text('printf "%s\\n" "$RULES_MSBUILD_DOTNET_ROOT" "$RULES_MSBUILD_BAZELISK"\n')
        binaries = self.root / 'bin'; binaries.mkdir()
        bazelisk = binaries / 'bazelisk'
        bazelisk.write_text('#!/bin/sh\npwd > "' + str(marker) + '"\nprintf "%s\\n" "' + str(sdk) + '"\n')
        bazelisk.chmod(0o755)
        script = self.root / 'rehearse.sh'
        script.write_text(setup.rehearsal_script(dict(bazelVersion='9.3.3', cacheUrl='http://cache')).replace('/demo/rules', str(rules)))
        env = dict(os.environ, PATH=str(binaries) + os.pathsep + os.environ.get('PATH', ''))
        env.pop('RULES_MSBUILD_DOTNET_ROOT', None); env.pop('RULES_MSBUILD_BAZELISK', None)
        env.pop('RULES_MSBUILD_BAZEL', None); env.pop('RULES_MSBUILD_BAZEL_MODE', None)
        result = subprocess.check_output(['bash', str(script), '/tmp/report'], env=env, text=True)
        self.assertEqual(result.splitlines(), [str(sdk), str(bazelisk)])
        self.assertEqual(marker.read_text().strip(), str(rules))

    def test_archive_persists_proof_before_delete_and_supports_missing_producer(self):
        def deleted(*command):
            saved = json.loads((self.root / 'setup.json').read_text())
            self.assertEqual(saved['producerArchive']['seedSha256'], setup.digest(self.root / 'seed.json'))
        self.call.side_effect = deleted
        setup.archive_producer(self.root, self.state)
        self.call.assert_called_once_with('container', 'delete', 'producer')
        self.inspect.return_value = None
        self.assertIsNone(setup.verify_producer(self.root, self.state))
        setup.archive_producer(self.root, self.state)
        self.assertEqual(self.call.call_count, 1)

    def test_live_producer_never_deleted(self):
        self.row['status']['state'] = 'running'
        with self.assertRaisesRegex(ValueError, 'Stop this setup'):
            setup.archive_producer(self.root, self.state)
        self.call.assert_not_called()

    def test_foreign_producer_never_deleted(self):
        self.row['configuration']['labels']['rules-msbuild.demo'] = 'someone-else'
        with self.assertRaisesRegex(ValueError, 'ownership'):
            setup.archive_producer(self.root, self.state)
        self.call.assert_not_called()

    def test_missing_producer_without_proof_rejected(self):
        self.inspect.return_value = None
        with self.assertRaisesRegex(ValueError, 'without a verified archive'):
            setup.verify_producer(self.root, self.state)

    def test_changed_retained_inputs_rejected_after_deletion(self):
        setup.archive_producer(self.root, self.state)
        self.inspect.return_value = None
        for name in ['rules.tar', 'inputs.tar.gz', 'seed.json']:
            with self.subTest(name=name):
                path = self.root / name
                original = path.read_bytes()
                path.write_bytes(b'changed')
                with self.assertRaises(ValueError):
                    setup.verify_producer(self.root, self.state)
                path.write_bytes(original)

    def test_unverified_checkpoint_never_deleted(self):
        (self.root / 'inputs.tar.gz').write_bytes(b'changed')
        with self.assertRaisesRegex(ValueError, 'checkpoint changed'):
            setup.archive_producer(self.root, self.state)
        self.call.assert_not_called()

    def test_failed_delete_can_resume_from_persisted_proof(self):
        self.call.side_effect = RuntimeError('interrupted deletion')
        with self.assertRaises(RuntimeError):
            setup.archive_producer(self.root, self.state)
        saved = json.loads((self.root / 'setup.json').read_text())
        self.inspect.return_value = None
        self.assertIsNone(setup.verify_producer(self.root, saved))

    def run_consumer(self, policy=None, override=None, seeded='yes'):
        self.state['options'] = {} if policy is None else dict(testCache=policy)
        self.state.update(version=1, kind="runtime-demo", consumer='consumer', cache=None)
        setup.save_state(self.root / 'setup.json', self.state)
        (self.root / 'seed.json').write_text(json.dumps({} if seeded is None else dict(testCachePolicy=seeded)))
        consumer = dict(self.row, status=dict(state='running'))
        self.inspect.side_effect = lambda name: self.row if name == 'producer' else consumer
        command = ['setup-runtime-demo.py', str(self.root), '--run=/tmp/fresh-demo']
        if override:
            command.append('--test-cache=' + override)
        with patch.object(sys, 'argv', command), patch.object(setup.platform, 'system', return_value='Darwin'), \
            patch.object(setup.platform, 'machine', return_value='arm64'), patch.object(setup.shutil, 'which', return_value='/tool'):
            setup.main()
        return self.call.call_args.args

    def test_new_saved_policy_requires_remote_results(self):
        command = self.run_consumer('yes')
        self.assertIn('--test-cache=yes', command)
        self.assertIn('--require-test-recovery', command)

    def test_actual_execution_override_keeps_seeded_setup(self):
        command = self.run_consumer('yes', 'no')
        self.assertIn('--test-cache=no', command)
        self.assertNotIn('--require-test-recovery', command)
        self.assertEqual(json.loads((self.root / 'setup.json').read_text())['options']['testCache'], 'yes')

    def test_old_setup_retains_actual_execution(self):
        command = self.run_consumer(seeded=None)
        self.assertFalse(any(part.startswith('--test-cache=') for part in command))
        self.assertNotIn('--require-test-recovery', command)

    def test_actual_override_on_old_frozen_guest_needs_no_new_option(self):
        command = self.run_consumer(override='no', seeded=None)
        self.assertFalse(any(part.startswith('--test-cache=') for part in command))

    def test_old_seed_cannot_claim_cached_recovery(self):
        with self.assertRaisesRegex(ValueError, 'did not seed cached tests'):
            self.run_consumer(override='yes', seeded='no')
        self.call.assert_not_called()

    def test_resume_missing_directory_raises_value_error_without_disk_check(self):
        missing = self.root / 'missing-demo'
        args = SimpleNamespace(resume=True, image=None, cache_url=None, prepared_inputs=None,
                               prepared_sha256=None, test_cache=None)
        with patch.object(setup, 'require_disk_space', side_effect=AssertionError('disk check ran')):
            with self.assertRaisesRegex(ValueError, 'does not exist'):
                setup.prepare(args, missing)
        self.assertFalse(missing.exists())


if __name__ == '__main__':
    unittest.main()
