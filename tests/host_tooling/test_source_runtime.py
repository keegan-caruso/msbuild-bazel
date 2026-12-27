"""Standalone runtime acquisition and nested Bazel invocation controls."""
import hashlib
import json
import os
import socket
from contextlib import chdir
from pathlib import Path
import subprocess
import sys
import tempfile
import tarfile
import unittest

if os.name == 'nt':
    raise unittest.SkipTest('Linux source-runtime actions and fcntl locks require POSIX')
from unittest.mock import patch
from types import SimpleNamespace

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'scripts'))
from source_runtime.common import selected_bazel_version, validate_bazel_version
from source_runtime.recipes import read_recipe
from source_runtime.state import stage_source, digest, locked_state, save
from source_runtime.validation import bazel_cache_read_only
from source_runtime.linux import launcher, build_command
from source_runtime import apple, linux, native, common, acquisition
sys.path.insert(0, str(ROOT / 'tests/graph_build/upstream'))
from runtime_product_inventory import configure_sync, inventory
import runtime_source_compatibility as compatibility


class SourceRuntimeSetupTests(unittest.TestCase):
    def test_tools_use_explicit_inputs_without_querying_bazel(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary).resolve()
            sdk = root / 'SDK with spaces'; sdk.mkdir()
            (sdk / 'dotnet').write_bytes(b'declared SDK')
            bazelisk = root / 'bazelisk'; bazelisk.write_text('#!/bin/sh\n'); bazelisk.chmod(0o755)
            env = dict(RULES_MSBUILD_DOTNET_ROOT=str(sdk), RULES_MSBUILD_BAZELISK=str(bazelisk), PATH='')
            with patch.object(common.subprocess, 'check_output') as query:
                self.assertEqual(common.selected_sdk(env), sdk)
                self.assertEqual(common.selected_bazelisk(env), bazelisk)
                query.assert_not_called()
            self.assertEqual(common.selected_bazelisk({'PATH': str(root)}), bazelisk)
            with self.assertRaisesRegex(ValueError, 'bazelisk on PATH'):
                common.selected_bazelisk({'PATH': ''})
            env['RULES_MSBUILD_DOTNET_ROOT'] = str(root / 'missing')
            with self.assertRaisesRegex(ValueError, 'missing bootstrap tool'):
                common.selected_sdk(env)

    def test_bazel_executable_priority_and_empty_overrides(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary).resolve()
            for name in ['bazelisk', 'custom bazel', 'custom bazelisk']:
                path = root / name; path.write_text('#!/bin/sh\n'); path.chmod(0o755)
            env = dict(PATH=str(root), RULES_MSBUILD_BAZELISK=str(root / 'custom bazelisk'),
                       RULES_MSBUILD_BAZEL=str(root / 'custom bazel'))
            self.assertEqual(common.selected_bazelisk(env), root / 'custom bazel')
            env['RULES_MSBUILD_BAZEL'] = ''
            self.assertEqual(common.selected_bazelisk(env), root / 'custom bazelisk')
            env['RULES_MSBUILD_BAZELISK'] = ''
            self.assertEqual(common.selected_bazelisk(env), root / 'bazelisk')
            env['RULES_MSBUILD_BAZEL'] = str(root / 'missing')
            with self.assertRaisesRegex(ValueError, 'Provide RULES_MSBUILD_BAZEL'):
                common.selected_bazelisk(env)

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

    def test_sdk_query_runs_in_rules_repository_and_preserves_native_path(self):
        with tempfile.TemporaryDirectory() as temporary:
            sdk = Path(temporary).resolve() / 'SDK with spaces'; sdk.mkdir()
            (sdk / 'dotnet').write_bytes(b'declared SDK')
            with patch.object(common, 'selected_bazelisk', return_value=Path('/external/bazelisk')), \
                 patch.object(common.subprocess, 'check_output', return_value=str(sdk) + '\n') as query:
                self.assertEqual(common.selected_sdk({}), sdk)
                self.assertEqual(query.call_args.args[0], ['/external/bazelisk', 'run',
                    '//tests/suites:dotnet', '--', '--print-sdk-root'])
                self.assertEqual(query.call_args.kwargs['cwd'], ROOT)
                self.assertEqual(query.call_args.kwargs['env']['USE_BAZEL_VERSION'], (ROOT / '.bazelversion').read_text().strip())
                query.return_value = 'unexpected log\n' + str(sdk) + '\n'
                with self.assertRaisesRegex(ValueError, 'one SDK root'):
                    common.selected_sdk({})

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

    def test_runtime_linker_adaptation_preserves_other_bytes_and_rejects_drift(self):
        original = b"prefix\nargBuilder.Append(new string('\\\\', numBackslash));\nsuffix\n"
        expected = b"prefix\nargBuilder.Append('\\\\', numBackslash);\nsuffix\n"
        with patch.object(compatibility, 'LINKER_SHA256', hashlib.sha256(original).hexdigest()):
            self.assertEqual(compatibility.compatible_source(compatibility.LINKER_DRIVER, original), expected)
            for changed in (original + b'changed', expected):
                with self.assertRaisesRegex(ValueError, 'source changed'):
                    compatibility.compatible_source(compatibility.LINKER_DRIVER, changed)
        self.assertEqual(compatibility.compatible_source('unrelated.cs', original), original)

    def test_saved_runtime_commands_disable_ambient_msbuild_server(self):
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary)
            save(base/'setup.json', dict(workspace=str(base/'workspace'), environment={
                'DOTNET_CLI_USE_MSBUILD_SERVER': 'true', 'MSBUILDUSESERVER': '1'}))
            with patch.dict(os.environ, {'DOTNET_CLI_USE_MSBUILD_SERVER': 'true', 'MSBUILDUSESERVER': '1'}), \
                    patch.object(common, 'selected_bazelisk', return_value=Path('/external/bazelisk')):
                for action in ('build', 'test', 'run'):
                    _, _, env = build_command(base, action)
                    self.assertEqual(env['DOTNET_CLI_USE_MSBUILD_SERVER'], 'false')
                    self.assertEqual(env['MSBUILDUSESERVER'], '0')

    def test_apple_setup_forwards_retained_bazel_cache_policy(self):
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary)
            (base/'rules').mkdir()
            archive = base/'rules.tar'; archive.write_bytes(b'frozen')
            state = dict(version=1, kind='apple-source-runtime', requestedImage=None, cacheUrl=None,
                bazelCacheReadOnly=True, bazelVersion=(ROOT/'.bazelversion').read_text().strip(),
                rulesSha256=digest(archive), id='owned', worker='worker', image='runtime@sha256:'+'a'*64)
            save(base/'setup.json', state)
            worker = dict(configuration=dict(labels={'rules-msbuild.source-runtime': 'owned'},
                image=dict(descriptor=dict(digest='sha256:'+'a'*64)), resources={'memoryInBytes': 8*1024**3}), status={'state': 'running'})
            args = SimpleNamespace(output=base, resume=True, native_toolchain=None, sandbox=None,
                registry=None, repository_cache=None, host_space_path=None, image=None, cache_url=None,
                source_archive=None)
            with patch.dict(os.environ, {}, clear=True), \
                 patch.object(apple.platform, 'machine', return_value='arm64'), \
                 patch.object(apple.shutil, 'which', return_value='container'), \
                 patch.object(apple, 'inspect_container', return_value=worker), \
                 patch.object(apple, 'run'), \
                 patch.object(apple.subprocess, 'Popen', side_effect=RuntimeError('captured')) as execute:
                with self.assertRaisesRegex(RuntimeError, 'captured'):
                    apple.setup(args)
                command = execute.call_args.args[0]
                self.assertIn('--bazel-cache-read-only', command)

    def test_bazel_read_only_wrapper_and_saved_identity(self):
        self.assertFalse(bazel_cache_read_only({}))
        self.assertTrue(bazel_cache_read_only({'bazelCacheReadOnly': True}))
        with self.assertRaisesRegex(ValueError, 'policy changed'):
            bazel_cache_read_only({}, True)
        with self.assertRaisesRegex(ValueError, 'policy changed'):
            bazel_cache_read_only({'bazelCacheReadOnly': True}, False)
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary)
            binary = base/'fake-bazel'
            binary.write_text('#!/usr/bin/env python3\nimport json,sys\nprint(json.dumps(sys.argv[1:]))\n')
            binary.chmod(0o755)
            wrapper = base/'bazelisk.sh'
            launcher(wrapper, binary, None, None, 'http://cache', bazel_read_only=True)
            args = json.loads(subprocess.check_output([wrapper, 'run', '//:app', '--config=custom', '--', '--remote_upload_local_results=true'], text=True))
            self.assertEqual(args[-3:], ['--remote_upload_local_results=false', '--', '--remote_upload_local_results=true'])
            for allowed in ('--remote_upload_local_results=false', '--noremote_upload_local_results'):
                arguments = json.loads(subprocess.check_output([wrapper, 'test', '//:app', allowed], text=True))
                self.assertIn(allowed, arguments)
                self.assertEqual(arguments[-1], '--remote_upload_local_results=false')
            for override in ('--remote_upload_local_results=true', '--remote_upload_local_results'):
                result = subprocess.run([wrapper, 'build', '//:app', override], capture_output=True, text=True)
                self.assertEqual(result.returncode, 2)
            save(base/'setup.json', dict(workspace=str(base/'workspace'), identity={'bazelCacheReadOnly': True},
                environment={'RULES_MSBUILD_BAZELISK': str(wrapper), 'RULES_MSBUILD_BAZEL': '/retired/launcher'}, bazelWrapperSha256=digest(wrapper)))
            with patch.dict(os.environ, {'RULES_MSBUILD_BAZELISK': '/host/override', 'RULES_MSBUILD_BAZEL': '/host/other'}):
                command, _, env = build_command(base, 'build')
                self.assertEqual(command[0], str(wrapper.resolve()))
                self.assertEqual(env['RULES_MSBUILD_BAZEL'], str(wrapper))
                self.assertEqual(env['RULES_MSBUILD_BAZELISK'], str(wrapper))
            wrapper.write_text('changed')
            with self.assertRaisesRegex(ValueError, 'wrapper is missing or changed'):
                build_command(base, 'build')

    def test_apple_run_forwards_saved_bazel_policy_before_app_arguments(self):
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary)
            state = dict(kind='apple-source-runtime', version=1, ready=True, id='owned', worker='worker',
                image='runtime@sha256:'+'a'*64, bazelCacheReadOnly=True)
            save(base/'setup.json', state)
            worker = dict(configuration=dict(labels={'rules-msbuild.source-runtime': 'owned'},
                image=dict(descriptor=dict(digest='sha256:'+'a'*64)),
                resources={'memoryInBytes': 8*1024**3}), status={'state': 'running'})
            with patch.dict(os.environ, {}, clear=True), \
                 patch.object(apple, 'inspect_container', return_value=worker), \
                 patch.object(apple.subprocess, 'run', return_value=SimpleNamespace(returncode=0)) as execute:
                with self.assertRaisesRegex(ValueError, 'policy changed'):
                    apple.operate(SimpleNamespace(output=base, test=False, bazel_cache_read_only=False), [])
                execute.assert_not_called()
                self.assertEqual(apple.operate(SimpleNamespace(output=base, test=False), ['app arg']), 0)
            self.assertEqual(execute.call_args.args[0][-3:], ['--bazel-cache-read-only', '--', 'app arg'])

    def test_apple_memory_selection_is_frozen_and_matches_worker(self):
        self.assertEqual(apple.worker_memory({}), 8)
        self.assertEqual(apple.worker_memory({'workerMemoryGiB': 12}), 12)
        self.assertEqual(apple.worker_memory({'workerMemoryGiB': 12}, 12), 12)
        for invalid in (0, -1, '12', True):
            with self.assertRaisesRegex(ValueError, 'Invalid saved'):
                apple.worker_memory({'workerMemoryGiB': invalid})
        with self.assertRaisesRegex(ValueError, 'memory changed'):
            apple.worker_memory({}, 12)
        worker = {'configuration': {'resources': {'memoryInBytes': 12*1024**3}}}
        apple.validate_worker_memory(worker, 12)
        with self.assertRaisesRegex(ValueError, 'memory differs'):
            apple.validate_worker_memory(worker, 8)

    def test_apple_run_rejects_changed_memory_before_starting_worker(self):
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary)
            save(base/'setup.json', dict(kind='apple-source-runtime', version=1, ready=True, id='owned',
                worker='worker', image='runtime@sha256:'+'a'*64, workerMemoryGiB=12))
            args = SimpleNamespace(output=base, test=False, worker_memory_gib=8)
            with patch.dict(os.environ, {}, clear=True), patch.object(apple, 'run') as run:
                with self.assertRaisesRegex(ValueError, 'memory changed'):
                    apple.operate(args, [])
                run.assert_not_called()
            args.worker_memory_gib = None
            worker = dict(configuration=dict(labels={'rules-msbuild.source-runtime': 'owned'},
                image=dict(descriptor=dict(digest='sha256:'+'a'*64)),
                resources={'memoryInBytes': 8*1024**3}), status={'state': 'stopped'})
            with patch.dict(os.environ, {}, clear=True), patch.object(apple, 'run') as run, \
                 patch.object(apple, 'inspect_container', return_value=worker):
                with self.assertRaisesRegex(ValueError, 'memory differs'):
                    apple.operate(args, [])
                run.assert_not_called()

    def test_worker_memory_cli_rejects_invalid_values_and_linux_use(self):
        command = [sys.executable, str(ROOT/'scripts/setup-source-runtime.py'), '/unused']
        for value in ('0', '-1', '1.5', '12G'):
            result = subprocess.run(command + ['--worker-memory-gib', value], capture_output=True, text=True)
            self.assertEqual(result.returncode, 2)
            self.assertIn('positive integer', result.stderr)
        help_result = subprocess.run(command + ['--help'], capture_output=True, text=True)
        self.assertIn('--worker-memory-gib', help_result.stdout)
        code = ('import platform,runpy,sys; platform.system=lambda: "Linux"; '
                'sys.argv=["setup-source-runtime.py", "/unused", "--worker-memory-gib", "12"]; '
                'runpy.run_path(sys.argv[0], run_name="__main__")')
        result = subprocess.run([sys.executable, '-c', code], cwd=ROOT/'scripts', capture_output=True, text=True)
        self.assertEqual(result.returncode, 2)
        self.assertIn('Apple Container setup options', result.stderr)

    def test_apple_relay_freezes_socket_and_validates_url_and_mount(self):
        with tempfile.TemporaryDirectory() as temporary:
            path = str((Path(temporary) / 'relay.sock').resolve())
            with socket.socket(socket.AF_UNIX) as server:
                with chdir(Path(path).parent):
                    server.bind(Path(path).name)
                with patch.dict(os.environ, {'RULES_MSBUILD_SHARED_CACHE_SOCKET': path}, clear=True):
                    self.assertEqual(apple.cache_socket('https://cache.example:8443'), path)
                    for url in ('http://cache.example', 'https://127.0.0.1', 'https://user:pass@cache.example', 'https://cache.example/?token=x', 'https://cache.example/#fragment'):
                        with self.assertRaises(ValueError):
                            apple.cache_socket(url)
                    with self.assertRaisesRegex(ValueError, 'socket changed'):
                        apple.cache_socket('https://cache.example', {})
                with patch.dict(os.environ, {}, clear=True):
                    state = {'cacheSocket': path}
                    self.assertEqual(apple.cache_socket('https://cache.example', state), path)
                    self.assertIsNone(apple.cache_socket(None, {}))
                worker = {'configuration': {'mounts': [{'source': path, 'destination': apple.RELAY_SOCKET}]}}
                apple.validate_relay_mount(worker, path)
                worker['configuration']['mounts'][0]['source'] = '/different'
                with self.assertRaisesRegex(ValueError, 'mount differs'):
                    apple.validate_relay_mount(worker, path)
            Path(path).unlink()
            with patch.dict(os.environ, {'RULES_MSBUILD_SHARED_CACHE_SOCKET': path}, clear=True):
                with self.assertRaisesRegex(ValueError, 'existing host UNIX socket'):
                    apple.cache_socket('https://cache.example')

    def test_apple_setup_mounts_socket_before_extract_and_relay(self):
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary).resolve()
            path = str(base/'relay.sock')
            with socket.socket(socket.AF_UNIX) as server:
                with chdir(Path(path).parent):
                    server.bind(Path(path).name)
                (base/'rules').mkdir()
                archive = base/'rules.tar'; archive.write_bytes(b'frozen')
                state = dict(version=1, kind='apple-source-runtime', requestedImage=None,
                    cacheUrl='https://cache.example', cacheSocket=path, workerMemoryGiB=12, bazelCacheReadOnly=True,
                    bazelVersion=(ROOT/'.bazelversion').read_text().strip(), rulesSha256=digest(archive),
                    id='owned', worker='worker', image='runtime@sha256:'+'a'*64)
                save(base/'setup.json', state)
                args = SimpleNamespace(output=base, resume=True, native_toolchain=None, sandbox=None,
                    registry=None, repository_cache=None, host_space_path=None, image=None, cache_url=None,
                    source_archive=None, worker_memory_gib=12)
                with patch.dict(os.environ, {}, clear=True), \
                     patch.object(apple.platform, 'machine', return_value='arm64'), \
                     patch.object(apple.shutil, 'which', return_value='container'), \
                     patch.object(apple, 'inspect_container', return_value=None), \
                     patch.object(apple, 'run') as run, \
                     patch.object(apple.subprocess, 'Popen', side_effect=RuntimeError('captured')) as execute:
                    with self.assertRaisesRegex(RuntimeError, 'captured'):
                        apple.setup(args)
                calls = [call.args[0] for call in run.call_args_list]
                self.assertIn(path+':'+apple.RELAY_SOCKET, calls[0])
                self.assertEqual(calls[0][calls[0].index('--memory')+1], '12G')
                self.assertEqual(calls[1][:4], ['container', 'exec', 'worker', 'sh'])
                self.assertEqual(calls[1][6], 'extract-rules')
                self.assertEqual(calls[2][:4], ['container', 'exec', 'worker', 'sh'])
                self.assertEqual(calls[2][6], 'relay')

    def test_apple_relay_is_started_after_restoring_owned_worker(self):
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary)
            path = str((base/'relay.sock').resolve())
            with socket.socket(socket.AF_UNIX) as server:
                with chdir(Path(path).parent):
                    server.bind(Path(path).name)
                state = dict(kind='apple-source-runtime', version=1, ready=True, id='owned', worker='worker',
                    image='runtime@sha256:'+'a'*64, cacheSocket=path, cacheUrl='https://cache.example')
                save(base/'setup.json', state)
                worker = dict(configuration=dict(labels={'rules-msbuild.source-runtime': 'owned'},
                    image=dict(descriptor=dict(digest='sha256:'+'a'*64)),
                    mounts=[dict(source=path, destination=apple.RELAY_SOCKET)], resources={'memoryInBytes': 8*1024**3}), status={'state': 'stopped'})
                with patch.dict(os.environ, {}, clear=True), \
                     patch.object(apple, 'inspect_container', return_value=worker), \
                     patch.object(apple, 'run') as run, \
                     patch.object(apple.subprocess, 'run', return_value=SimpleNamespace(returncode=0)):
                    self.assertEqual(apple.operate(SimpleNamespace(output=base, test=False), []), 0)
                self.assertEqual(run.call_args_list[0].args[0], ['container', 'start', 'worker'])
                command = run.call_args_list[1].args[0]
                self.assertEqual(command[:4], ['container', 'exec', 'worker', 'sh'])
                self.assertEqual(command[-1], 'https://cache.example')
                self.assertIn('kill "$pid"', command[5])
                self.assertIn('rm -f "$ready" "$pidfile"', command[5])

    def test_apple_relay_failed_start_and_timeout_remove_owned_state(self):
        with patch.object(apple, 'run') as run:
            apple.start_relay('worker', 'https://cache.example')
        original = run.call_args.args[0][5]
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            for mode in ('fail', 'timeout'):
                fake = root/'fake-python'
                fake.write_text('#!/bin/sh\n' + ('exit 7\n' if mode == 'fail' else 'echo $$ > "'+str(root/'child')+'"\nexec sleep 30\n'))
                fake.chmod(0o755)
                script = original.replace('/tmp/rules-msbuild-source-runtime-relay', str(root/'relay'))
                script = script.replace('nohup python3 ', 'nohup '+str(fake)+' ')
                script = script.replace('seq 1 100', 'seq 1 2')
                result = subprocess.run(['sh', '-c', script, 'relay', 'https://cache.example'], capture_output=True, text=True, timeout=5)
                self.assertNotEqual(result.returncode, 0)
                self.assertFalse((root/'relay.pid').exists())
                self.assertFalse((root/'relay.ready').exists())
                if mode == 'timeout':
                    self.assertIn('timed out', result.stderr)
                    pid = int((root/'child').read_text())
                    with self.assertRaises(ProcessLookupError):
                        os.kill(pid, 0)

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

    def test_apple_resume_rejects_bazel_override_before_container_work(self):
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary)
            save(base/'setup.json', dict(version=1, kind='apple-source-runtime',
                requestedImage=None, cacheUrl=None, bazelVersion='old'))
            args = SimpleNamespace(output=base, resume=True, native_toolchain=None, sandbox=None,
                registry=None, repository_cache=None, host_space_path=None, image=None, cache_url=None)
            with patch.object(apple.platform, 'machine', return_value='arm64'), \
                 patch.object(apple.shutil, 'which', return_value='container'), \
                 patch.dict(os.environ, {'USE_BAZEL_VERSION': 'new'}), \
                 patch.object(apple, 'run') as run:
                with self.assertRaisesRegex(ValueError, 'Bazel version changed'):
                    apple.setup(args)
                run.assert_not_called()
            self.assertEqual(json.loads((base/'setup.json').read_text())['bazelVersion'], 'old')

    def test_prepared_restore_omits_retired_reuse_inputs(self):
        with tempfile.TemporaryDirectory() as temporary:
            output = Path(temporary)/'mappings.json'
            command = [sys.executable, str(ROOT/'tests/graph_build/upstream/runtime_contract.py'),
                str(output)]
            self.assertFalse(output.exists())
            subprocess.run(command + ['--prepared-restore', '--platform=linux-arm64'], check=True)
            mapping = json.loads(output.read_text())
            self.assertNotIn('restoreReuseInputs', mapping)
            self.assertNotIn('evaluationReuseInputs', mapping['projectDefaults'])

    def test_runtime_contract_declares_late_vb_resource_and_outer_tool_roles(self):
        with tempfile.TemporaryDirectory() as temporary:
            output = Path(temporary)/'mappings.json'
            subprocess.run([sys.executable, str(ROOT/'tests/graph_build/upstream/runtime_contract.py'), str(output),
                '--platform=linux-arm64', '--prepared-restore', '--resolve-references'], check=True)
            mapping = json.loads(output.read_text())
            project = 'src/libraries/Microsoft.VisualBasic.Core/src/Microsoft.VisualBasic.Core.vbproj'
            binding = mapping['projects'][project]
            for variant in [binding] + list(binding.get('frameworkOverrides', {}).values()):
                self.assertFalse(variant['referenceBoundary'])
                self.assertIn(project.removesuffix('Microsoft.VisualBasic.Core.vbproj')+'ILLink/ILLink.Descriptors.Windows.xml',
                    variant['documents'][project]['inputs'])
            generator = mapping['projects']['src/libraries/System.Text.Json/src/System.Text.Json.csproj']
            self.assertTrue(generator['implementationDependencies'])
            self.assertEqual(generator['frameworkOverrides']['']['implementationDependencies'], [])

    def test_product_inventory_keeps_project_metadata_when_reading_binplace_items(self):
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary)
            source = base/'source'; source.mkdir()
            mapping = base/'mappings.json'
            mapping.write_text(json.dumps(dict(projectDefaults=dict(outputFiles=[]), projects={})))
            names = ['System%03d' % index for index in range(172)]
            def query(command, **kwargs):
                root = kwargs['cwd']
                if command[1] == 'restore':
                    return SimpleNamespace(returncode=0)
                if '-t:ResolveP2PReferences' in command:
                    items = [dict(FullPath=str(root/(name+'.csproj')), NearestTargetFramework='net10.0',
                        HasSingleTargetFramework='true' if index == 0 else 'false') for index,name in enumerate(names)]
                    result = dict(Items=dict(ProjectReference=items))
                else:
                    name = Path(command[2]).stem
                    result = dict(Items=dict(BinPlaceDir=[dict(Identity=str(root/'artifacts/bin/runtime'))]),
                        Properties=dict(TargetFileName=name+'.dll', GenerateDocumentationFile='false', DebugType='none'))
                return SimpleNamespace(returncode=0, stdout=json.dumps(result), stderr='')
            required = json.dumps(dict(Items=dict(NetCoreAppLibrary=[dict(Identity=name) for name in names])))
            with patch('runtime_product_inventory.subprocess.check_output', return_value=required), patch('runtime_product_inventory.subprocess.run', side_effect=query):
                inventory(source, base/'feed', base/'sdk', base/'product.json', mapping, base)
            product = json.loads((base/'product.json').read_text())
            self.assertTrue(product['producers']['System000.dll']['singleTarget'])
            self.assertFalse(product['producers']['System001.dll']['singleTarget'])
            configured = json.loads(mapping.read_text())['projects']['System000.csproj']['frameworkOverrides']['net10.0']
            self.assertEqual(configured['outputFiles'], ['artifacts/bin/runtime/System000.dll'])

    def test_product_roots_keep_single_target_frameworks_project_owned(self):
        with tempfile.TemporaryDirectory() as temporary:
            base=Path(temporary)
            descriptor=base/'product.json'
            descriptor.write_text(json.dumps({'producers':{
                'Single.dll':dict(project='Single/Single.csproj',framework='net10.0',singleTarget=True),
                'Multi.dll':dict(project='Multi/Multi.csproj',framework='net10.0-linux',singleTarget=False)}}))
            mapping=base/'mappings.json'
            mapping.write_text(json.dumps({'entryProperties':{'old/dirs.proj':{'TargetFramework':'net10.0-linux'}}}))
            entries,overrides=configure_sync(descriptor,mapping)
            self.assertEqual(entries,['Multi/Multi.csproj','Single/Single.csproj'])
            self.assertNotIn('TargetFramework',overrides['Single/Single.csproj'])
            self.assertEqual(overrides['Multi/Multi.csproj']['TargetFramework'],'net10.0-linux')
            self.assertEqual(json.loads(mapping.read_text())['entryProperties'],overrides)

    def test_removed_qualification_cache_option_is_rejected(self):
        with tempfile.TemporaryDirectory() as temporary:
            base=Path(temporary)
            result=subprocess.run([sys.executable,str(ROOT/'tests/graph_build/upstream/runtime_downloaded_prepare.py'),
                str(base/'source.tar.gz'),str(base/'output'),'--qualification-cache'],
                text=True,capture_output=True)
            self.assertEqual(result.returncode,2)
            self.assertIn('unrecognized arguments: --qualification-cache',result.stderr)
            self.assertFalse((base/'output').exists())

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

    def test_automatic_apple_resume_rejects_changed_rules_and_options_without_writes(self):
        with tempfile.TemporaryDirectory() as temporary:
            base=Path(temporary)
            state=dict(version=1,kind='apple-source-runtime',sourceIdentity='old',requestedImage='pinned-image',cacheUrl='http://cache')
            save(base/'setup.json',state)
            sentinel=base/'keep';sentinel.write_text('retained')
            def arguments():
                return SimpleNamespace(output=base,resume=False,native_toolchain=None,sandbox=None,registry=None,
                    repository_cache=None,host_space_path=None,image=None,cache_url=None)
            with patch.object(apple.platform,'machine',return_value='arm64'), patch.object(apple.shutil,'which',return_value='container'), \
                 patch.object(apple,'rules_identity',return_value='current'):
                with self.assertRaisesRegex(ValueError,'matching owned setup inputs'):
                    apple.setup(arguments())
                state['sourceIdentity']='current'
                save(base/'setup.json',state)
                args=arguments();args.cache_url='http://changed-cache'
                with self.assertRaisesRegex(ValueError,'options changed'):
                    apple.setup(args)
            self.assertEqual(sentinel.read_text(),'retained')
            self.assertEqual(json.loads((base/'setup.json').read_text()),state)

    def test_nested_bazel_options_preserve_arguments_and_do_not_execute_shell(self):
        with tempfile.TemporaryDirectory() as temporary:
            base = Path(temporary)
            binary = base/'fake bazelisk'
            binary.write_text('#!/usr/bin/env python3\nimport json,sys\nprint(json.dumps(sys.argv[1:]))\n')
            binary.chmod(0o755)
            script = base/'wrapper'
            marker = base/'injected'
            cache = 'https://cache.invalid/$(touch ' + str(marker) + ')'
            launcher(script, binary, 'file:///registry with spaces', base/'acquisition cache', cache)
            result = subprocess.check_output([script,'--output_base=/base with spaces','run','//:sync','--','--check'],text=True)
            arguments = json.loads(result)
            self.assertEqual(arguments[:2], ['--output_base=/base with spaces','run'])
            self.assertIn('--registry=file:///registry with spaces',arguments)
            self.assertIn('--remote_cache=' + cache,arguments)
            self.assertIn('--remote_max_connections=8', arguments)
            self.assertIn('--remote_timeout=60s', arguments)
            self.assertFalse(any(arg.startswith('--action_env=') for arg in arguments))
            self.assertFalse(any(arg.startswith('--remote_upload_local_results') for arg in arguments))
            self.assertEqual(arguments[-3:],['//:sync','--','--check'])
            self.assertFalse(marker.exists())
            self.assertEqual(json.loads(subprocess.check_output([script,'--version'],text=True)),['--version'])
            launcher(script, binary, None, None, None)
            uncached = json.loads(subprocess.check_output([script, 'build', '//:target'], text=True))
            self.assertFalse(any(arg.startswith(('--remote_cache=', '--remote_cache_async=', '--remote_max_connections=', '--remote_timeout=')) for arg in uncached))

    def test_apple_run_requires_owned_worker_and_pinned_image(self):
        with tempfile.TemporaryDirectory() as temporary:
            base=Path(temporary)
            state=dict(kind='apple-source-runtime',version=1,ready=True,id='owned',worker='owned-worker',image='runtime@sha256:'+'a'*64)
            save(base/'setup.json',state)
            args=SimpleNamespace(output=base,test=False)
            for label, digest, message in [('other','a'*64,'ownership'),('owned','b'*64,'image differs')]:
                worker={'configuration':{'labels':{'rules-msbuild.source-runtime':label},'image':{'descriptor':{'digest':'sha256:'+digest}}},'status':{'state':'stopped'}}
                with patch.object(apple,'inspect_container',return_value=worker), patch.object(apple,'run') as action, patch.object(apple.subprocess,'run') as execute:
                    with self.assertRaisesRegex(ValueError,message):
                        apple.operate(args,[])
                    action.assert_not_called()
                    execute.assert_not_called()

    def test_apple_run_starts_only_the_owned_worker_and_preserves_app_arguments(self):
        with tempfile.TemporaryDirectory() as temporary:
            base=Path(temporary)
            state=dict(bazelCacheReadOnly=True,kind='apple-source-runtime',version=1,ready=True,id='owned',worker='owned-worker',image='runtime@sha256:'+'a'*64)
            save(base/'setup.json',state)
            worker={'configuration':{'labels':{'rules-msbuild.source-runtime':'owned'},'image':{'descriptor':{'digest':'sha256:'+'a'*64}},'resources':{'memoryInBytes':8*1024**3}},'status':{'state':'stopped'}}
            with patch.object(apple,'inspect_container',return_value=worker), patch.object(apple,'run') as action, patch.object(apple.subprocess,'run',return_value=SimpleNamespace(returncode=0)) as execute:
                self.assertEqual(apple.operate(SimpleNamespace(output=base,test=False),['--test','argument with spaces']),0)
                action.assert_called_once_with(['container','start','owned-worker'])
                self.assertEqual(execute.call_args.args[0][-5:],['--run','--bazel-cache-read-only','--','--test','argument with spaces'])

    def test_run_uses_the_prepared_workspace_and_forwards_arguments(self):
        with tempfile.TemporaryDirectory() as temporary, \
                patch.object(common, 'selected_bazelisk', return_value=Path('/external/bazelisk')):
            base = Path(temporary)
            (base/'setup.json').write_text(json.dumps(dict(workspace=str(base/'workspace'),environment={'USE_BAZEL_VERSION':'9.3.3'})))
            command,cwd,env=build_command(base,'run',['--describe-runtime','argument with spaces'])
            self.assertEqual(cwd,base/'workspace')
            self.assertEqual(command[-3:],['--','--describe-runtime','argument with spaces'])
            self.assertIn('//:app',command)
            self.assertEqual(env['USE_BAZEL_VERSION'],'9.3.3')
            test,_,_=build_command(base,'test')
            self.assertIn('--nocache_test_results',test)
            self.assertIn('//:runtime_test',test)

    def test_apple_extract_rules_skips_tar_when_stamp_matches(self):
        with patch.object(apple, 'run') as run:
            apple.extract_rules('worker', 'a' * 64)
        original = run.call_args.args[0][5]
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            rules_dir = root / 'rules'
            archive = root / 'rules.tar'
            archive.write_bytes(b'not-a-tar')
            fake_bin = root / 'bin'
            fake_bin.mkdir()
            tar_log = root / 'tar.log'
            fake_tar = fake_bin / 'tar'
            fake_tar.write_text('#!/bin/sh\necho tar >> "' + str(tar_log) + '"\n')
            fake_tar.chmod(0o755)
            script = original.replace('/source-runtime/rules', str(rules_dir)).replace('/host/rules.tar', str(archive))
            env = dict(os.environ, PATH=str(fake_bin) + ':' + os.environ.get('PATH', ''))
            subprocess.run(['sh', '-c', script, 'extract-rules', 'a' * 64], env=env, check=True)
            self.assertEqual(tar_log.read_text().splitlines(), ['tar'])
            self.assertEqual((rules_dir / '.rules.sha256').read_text().strip(), 'a' * 64)
            # Second run with matching stamp skips tar completely.
            subprocess.run(['sh', '-c', script, 'extract-rules', 'a' * 64], env=env, check=True)
            self.assertEqual(tar_log.read_text().splitlines(), ['tar'])
            # Mismatched stamp re-extracts and updates the stamp.
            subprocess.run(['sh', '-c', script, 'extract-rules', 'b' * 64], env=env, check=True)
            self.assertEqual(tar_log.read_text().splitlines(), ['tar', 'tar'])
            self.assertEqual((rules_dir / '.rules.sha256').read_text().strip(), 'b' * 64)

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

    def test_invalid_options_never_create_output_directory(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            for label, overrides, env in [
                ('bad-image', {'image': 'ubuntu:latest'}, {}),
                ('bad-memory', {'worker_memory_gib': 0}, {}),
                ('bad-cache-url', {'cache_url': 'ftp://cache.example'}, {}),
                ('bad-socket', {'cache_url': 'https://cache.example'}, {'RULES_MSBUILD_SHARED_CACHE_SOCKET': str(root / 'missing.sock')}),
            ]:
                with self.subTest(apple=label):
                    base = root / ('apple-' + label)
                    args = SimpleNamespace(**(dict(output=base, resume=False, native_toolchain=None, sandbox=None,
                        registry=None, repository_cache=None, host_space_path=None, image=None, cache_url=None,
                        source_archive=None, worker_memory_gib=None, bazel_cache_read_only=None) | overrides))
                    with patch.dict(os.environ, env, clear=True), \
                         patch.object(apple.platform, 'machine', return_value='arm64'), \
                         patch.object(apple.shutil, 'which', return_value='container'), \
                         patch.object(apple, 'require_disk_space'):
                        with self.assertRaises(ValueError):
                            apple.setup(args)
                    self.assertFalse(base.exists())
                    self.assertFalse((base / 'setup.lock').exists())

            os_release = 'ID=ubuntu\nVERSION_ID="26.04"\n'
            meminfo = 'MemTotal: 8388608 kB\nSwapTotal: 0 kB\n'
            original_read_text = Path.read_text

            def fake_read_text(path, *args, **kwargs):
                if str(path) == '/etc/os-release':
                    return os_release
                if str(path) == '/proc/meminfo':
                    return meminfo
                return original_read_text(path, *args, **kwargs)

            for label, overrides, exc in [
                ('missing-sandbox', {'native_toolchain': root / 'tc.tar'}, ValueError),
                ('missing-files', {'native_toolchain': root / 'missing-tc', 'sandbox': root / 'missing-bwrap'}, FileNotFoundError),
                ('bad-cache-url', {'cache_url': 'ftp://cache.example'}, ValueError),
            ]:
                with self.subTest(linux=label):
                    base = root / ('linux-' + label)
                    args = SimpleNamespace(**(dict(output=base, resume=False, native_toolchain=None, sandbox=None,
                        registry=None, repository_cache=None, host_space_path=None, cache_url=None,
                        source_archive=None, bazel_cache_read_only=None, system_bwrap=None) | overrides))
                    with patch.object(linux.platform, 'system', return_value='Linux'), \
                         patch.object(linux.platform, 'machine', return_value='aarch64'), \
                         patch.object(linux.shutil, 'which', return_value='dpkg-deb'), \
                         patch.object(Path, 'read_text', autospec=True, side_effect=fake_read_text):
                        with self.assertRaises(exc):
                            linux.setup(args)
                    self.assertFalse(base.exists())
                    self.assertFalse((base / 'setup.lock').exists())

    def test_resume_missing_directory_raises_value_error_without_disk_check(self):
        with tempfile.TemporaryDirectory() as temporary:
            missing = Path(temporary) / 'missing'
            with self.assertRaisesRegex(ValueError, 'does not exist'), locked_state(missing, 'apple-source-runtime'):
                self.fail('resumed missing directory')
            self.assertFalse(missing.exists())

            apple_args = SimpleNamespace(output=missing, resume=True, native_toolchain=None, sandbox=None,
                registry=None, repository_cache=None, host_space_path=None, image=None, cache_url=None,
                source_archive=None, worker_memory_gib=None, bazel_cache_read_only=None)
            with patch.object(apple.platform, 'machine', return_value='arm64'), \
                 patch.object(apple.shutil, 'which', return_value='container'), \
                 patch.object(apple, 'require_disk_space', side_effect=AssertionError('disk check ran')):
                with self.assertRaisesRegex(ValueError, 'does not exist'):
                    apple.setup(apple_args)
            self.assertFalse(missing.exists())

            os_release = 'ID=ubuntu\nVERSION_ID="26.04"\n'
            meminfo = 'MemTotal: 8388608 kB\nSwapTotal: 0 kB\n'
            original_read_text = Path.read_text

            def fake_read_text(path, *args, **kwargs):
                if str(path) == '/etc/os-release':
                    return os_release
                if str(path) == '/proc/meminfo':
                    return meminfo
                return original_read_text(path, *args, **kwargs)

            linux_args = SimpleNamespace(output=missing, resume=True, native_toolchain=None, sandbox=None,
                registry=None, repository_cache=None, host_space_path=None, cache_url=None,
                source_archive=None, bazel_cache_read_only=None, system_bwrap=None)
            with patch.object(linux.platform, 'system', return_value='Linux'), \
                 patch.object(linux.platform, 'machine', return_value='aarch64'), \
                 patch.object(linux.shutil, 'which', return_value='dpkg-deb'), \
                 patch.object(Path, 'read_text', autospec=True, side_effect=fake_read_text):
                with self.assertRaisesRegex(ValueError, 'does not exist'):
                    linux.setup(linux_args)
            self.assertFalse(missing.exists())


if __name__ == '__main__':
    unittest.main()
