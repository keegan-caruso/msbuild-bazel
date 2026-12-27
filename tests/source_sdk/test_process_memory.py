"""Process measurement controls for the end-to-end SDK workload."""

import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch


sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'graph_build'))
import benchmark_host as bench
import process_memory


class SdkBenchmarkTests(unittest.TestCase):
    @unittest.skipUnless(sys.platform in ('darwin', 'linux'), 'native wait4 benchmark')
    def test_measure_propagates_failures(self):
        with self.assertRaises(subprocess.CalledProcessError):
            bench.measure([sys.executable, '-c', 'raise SystemExit(37)'], Path.cwd())
        seconds, rss, memory = bench.measure([sys.executable, '-c', 'pass'], Path.cwd())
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
        _, _, memory = bench.measure([sys.executable, '-c', parent], Path.cwd())
        self.assertGreaterEqual(memory['processesAtPeak'], 2)
        self.assertGreater(memory['peakSummedRssBytes'], 8388608)
        self.assertEqual(sum(memory['bytesByRoleAtPeak'].values()), memory['peakSummedRssBytes'])


if __name__ == '__main__':
    unittest.main()
