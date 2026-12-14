"""Producer and measurement controls for the end-to-end SDK workload."""

import ast
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

from source_action_prepare import write_bazel_files

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'graph_build'))
import sdk_benchmark as bench


class SdkBenchmarkTests(unittest.TestCase):
    def test_consumer_reuses_producer_but_not_state(self):
        with tempfile.TemporaryDirectory() as temporary:
            seed = Path(temporary) / 'seed'
            root = Path(temporary) / 'consumer'
            seed.mkdir()
            root.mkdir()
            pin = json.loads((bench.SOURCE / 'pin-linux-arm64-11.json').read_text())
            write_bazel_files(seed, bench.ROOT, pin=pin, managed_only=True)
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
            self.assertIn('source_sdk(name="sdk"', build)
            self.assertIn('managed_only=True', build)
            self.assertIn('app_graph(name="grouped")', build)
            self.assertIn('produced_managed_registered', (root / 'MODULE.bazel').read_text())
            self.assertFalse((root / 'bazel-bin').exists())
            self.assertTrue((root / 'sources.tar').samefile(seed / 'sources.tar'))
            self.assertFalse((root / 'MODULE.bazel.lock').samefile(seed / 'MODULE.bazel.lock'))

    def test_wrong_archive_fails_before_extraction(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / 'bad').write_bytes(b'unpinned')
            with self.assertRaisesRegex(ValueError, 'pinned'):
                bench.archive_sdk(root, root / 'bad', True)

    def test_expected_values_account_for_shared_leaf(self):
        self.assertEqual([result for _, result in bench.cases([8] * 8)], [80, 80, 81, 89, 89])

    @unittest.skipUnless(sys.platform in ('darwin', 'linux'), 'native wait4 benchmark')
    def test_measure_propagates_failures(self):
        with self.assertRaises(subprocess.CalledProcessError):
            bench.measure([sys.executable, '-c', 'raise SystemExit(37)'], bench.ROOT)
        seconds, rss = bench.measure([sys.executable, '-c', 'pass'], bench.ROOT)
        self.assertGreater(seconds, 0)
        self.assertGreater(rss, 0)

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
