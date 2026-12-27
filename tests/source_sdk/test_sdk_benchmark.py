"""Producer and measurement controls for the end-to-end SDK workload."""

import ast
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch


sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'graph_build'))
import sdk_benchmark as bench
import process_memory


class SdkBenchmarkTests(unittest.TestCase):
    def test_consumer_reuses_producer_but_not_state(self):
        with tempfile.TemporaryDirectory() as temporary:
            seed = Path(temporary) / 'seed'
            root = Path(temporary) / 'consumer'
            seed.mkdir()
            root.mkdir()
            pin = json.loads((bench.SOURCE / 'pin-linux-arm64-11.json').read_text())
            (seed / "MODULE.bazel").write_text('local_path_override(module_name="rules_msbuild",path=' + json.dumps(str(bench.ROOT)) +')\nregister_toolchains("//:produced_managed_registered")\n')
            (seed / "BUILD.bazel").write_text('load(":sdk_declarations.bzl", "sdk_targets")\nsdk_targets(sdk_version="11.0.100",runtime_version="11.0.0",architecture="arm64",managed_only=True)\n')
            for helper in ("sdk_declarations.bzl", "runtime_strip.bzl"):
                (seed / helper).write_bytes(Path(__file__).with_name(helper).read_bytes())
            receipt = dict(platform='linux-arm64', sourceRevision=pin['sourceRevision'])
            (seed / 'acquisition.json').write_text(json.dumps(receipt))
            for name in ['sources.tar', 'native.tar', 'bootstrap.tar', 'bwrap', 'Driver.csproj', 'Driver.cs',
                         'App.csproj', 'App.cs', 'app-contract.json', 'source_action.bzl', 'MODULE.bazel.lock']:
                (seed / name).touch()
            (seed / 'bazel-bin').mkdir()
            (root / 'BUILD.bazel').write_text('app_graph(name="grouped")\n')
            self.assertEqual(bench.source_sdk(root, seed), receipt)
            build = (root / 'BUILD.bazel').read_text()
            ast.parse(build)
            self.assertIn('sdk_targets(sdk_version=', build)
            self.assertEqual((root / 'sdk_declarations.bzl').read_bytes(), (seed / 'sdk_declarations.bzl').read_bytes())
            self.assertIn('managed_only=True', build)
            self.assertIn('app_graph(name="grouped")', build)
            self.assertIn('produced_managed_registered', (root / 'MODULE.bazel').read_text())
            self.assertFalse((root / 'bazel-bin').exists())
            self.assertTrue((root / 'sources.tar').samefile(seed / 'sources.tar'))
            self.assertFalse((root / 'MODULE.bazel.lock').samefile(seed / 'MODULE.bazel.lock'))

    def test_legacy_prepared_workspaces_do_not_require_macro(self):
        pin = json.loads((bench.SOURCE / 'pin-linux-arm64-11.json').read_text())
        for components in (False, True):
            with self.subTest(components=components), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                seed, consumer = root / 'seed', root / 'consumer'
                seed.mkdir()
                consumer.mkdir()
                receipt = dict(platform='linux-arm64', sourceRevision=pin['sourceRevision'])
                sources = ['sources.tar']
                if components:
                    receipt['components'] = {'sdk': []}
                    sources = ['component_action.bzl', 'component_sdk.sh', 'component_sdk.tar']
                (seed / 'acquisition.json').write_text(json.dumps(receipt))
                (seed / 'MODULE.bazel').write_text('local_path_override(path=' + json.dumps(str(bench.ROOT)) + ')')
                for name in [*sources, 'native.tar', 'bootstrap.tar', 'bwrap', 'Driver.csproj', 'Driver.cs',
                             'source_action.bzl', 'runtime_strip.bzl', 'App.csproj', 'App.cs', 'app-contract.json', 'BUILD.bazel']:
                    (seed / name).touch()
                (consumer / 'BUILD.bazel').touch()
                self.assertEqual(bench.source_sdk(consumer, seed), receipt)
                for name in sources:
                    self.assertTrue((consumer / name).samefile(seed / name))
                self.assertFalse((consumer / 'sdk_declarations.bzl').exists())

    def test_wrong_archive_fails_before_extraction(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / 'bad').write_bytes(b'unpinned')
            with self.assertRaisesRegex(ValueError, 'pinned'):
                bench.archive_sdk(root, root / 'bad', True)

    def test_direct_build_detects_checkout_writes(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / 'global.json').write_text('{}')
            (root / 'App').mkdir()
            code = root / 'App/Code.cs'
            code.write_text('class Example {}')
            graph = {'projects': [{'path': 'App/App.csproj'}]}
            original = bench.project_inputs(root, graph)
            code.write_text('class Changed {}')
            self.assertNotEqual(original, bench.project_inputs(root, graph))
            code.write_text('class Example {}')
            (root / 'App/obj').mkdir()
            self.assertNotEqual(original, bench.project_inputs(root, graph))
            (root / '.nuget').mkdir()
            with self.assertRaisesRegex(AssertionError, 'escaped the sandbox'):
                bench.project_inputs(root, graph)

    def test_expected_values_account_for_shared_leaf(self):
        self.assertEqual([result for _, result in bench.cases([8] * 8)], [80, 80, 81, 89, 89])

    @unittest.skipUnless(sys.platform in ('darwin', 'linux'), 'native wait4 benchmark')
    def test_measure_propagates_failures(self):
        with self.assertRaises(subprocess.CalledProcessError):
            bench.measure([sys.executable, '-c', 'raise SystemExit(37)'], bench.ROOT)
        seconds, rss, memory = bench.measure([sys.executable, '-c', 'pass'], bench.ROOT)
        self.assertGreater(seconds, 0)
        self.assertGreater(rss, 0)
        if sys.platform == 'darwin':
            self.assertIsNone(memory)

    def test_compiler_memory_includes_apphosts_and_managed_servers(self):
        with tempfile.TemporaryDirectory() as temporary:
            directory = Path(temporary)
            for command in [b'/sdk/csc', b'/sdk/vbc', b'/sdk/VBCSCompiler',
                            b'/sdk/dotnet\0/sdk/vbc.dll', b'dotnet\0exec\0/sdk/VBCSCompiler.dll']:
                with self.subTest(command=command):
                    (directory / 'cmdline').write_bytes(command + b'\0')
                    self.assertEqual(process_memory.role(directory), 'compiler')
            (directory / 'cmdline').write_bytes(b'/bin/cp\0/sdk/csc\0/sdk/vbc.dll\0/out/\0')
            self.assertEqual(process_memory.role(directory), 'other')
            (directory / 'cmdline').write_bytes(b'dotnet\0GraphBuild.dll\0/sdk/csc.dll\0')
            self.assertEqual(process_memory.role(directory), 'graph')

    def test_rss_tree_tracks_only_descendants_including_nested_workers(self):
        with tempfile.TemporaryDirectory() as temporary:
            proc = Path(temporary)

            def process(pid, parent, pages, args):
                directory = proc / str(pid)
                directory.mkdir()
                fields = ['R', str(parent)] + ['0'] * 19 + [str(pages)]
                (directory / 'stat').write_text(f'{pid} (a ) name) ' + ' '.join(fields))
                (directory / 'cmdline').write_bytes(b'\0'.join(args))

            process(10, 1, 9, [b'/bin/java'])
            process(11, 10, 7, [b'dotnet', b'exec', b'/x/GraphBuild.dll'])
            process(12, 11, 5, [b'dotnet', b'restore', b'secret.csproj'])
            process(13, 11, 6, [b'dotnet', b'/x/csc.dll'])
            process(14, 1, 100, [b'unrelated'])
            (proc / '15').mkdir()  # vanished during enumeration
            count, roles = process_memory.snapshot(10, proc, 16384)
            self.assertEqual(count, 4)
            self.assertEqual(roles, {'bazel': 9 * 16384, 'graph': 7 * 16384,
                                     'restore': 5 * 16384, 'compiler': 6 * 16384})

    @unittest.skipUnless(hasattr(os, 'sysconf'), 'POSIX page size')
    def test_peak_uses_concurrent_samples(self):
        from collections import Counter

        done = Mock()
        done.is_set.return_value = False
        done.wait.side_effect = [False, True]
        samples = [(2, Counter(graph=50, restore=40)), (2, Counter(graph=70, compiler=10))]
        with patch.object(process_memory, 'snapshot', side_effect=samples):
            memory = process_memory.sample_tree(1, done)
        self.assertEqual(memory['samples'], 2)
        self.assertEqual(memory['peakSummedRssBytes'], 90)
        self.assertEqual(memory['bytesByRoleAtPeak'], {'graph': 50, 'restore': 40})
        self.assertEqual(memory['peakBytesByRole'], {'graph': 70, 'restore': 40, 'compiler': 10})

    @unittest.skipUnless(sys.platform == 'linux', 'live Linux procfs')
    def test_live_child_memory(self):
        child = 'import time; data = bytearray(8388608); time.sleep(0.6)'
        parent = f'import subprocess, sys; subprocess.run([sys.executable, "-c", {child!r}], check=True)'
        _, _, memory = bench.measure([sys.executable, '-c', parent], bench.ROOT)
        self.assertGreaterEqual(memory['processesAtPeak'], 2)
        self.assertGreater(memory['peakSummedRssBytes'], 8388608)
        self.assertEqual(sum(memory['bytesByRoleAtPeak'].values()), memory['peakSummedRssBytes'])

    def test_diagnostics_excluded_only_at_graph_root(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / 'extras').mkdir()
            (root / 'extras/report.json').write_bytes(b'app')
            (root / 'report.json').write_bytes(b'timing')
            (root / 'report.binlog').write_bytes(b'internal')
            self.assertEqual(bench.product_bytes([root]), 3)


if __name__ == '__main__':
    unittest.main()
