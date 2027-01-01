"""Regression checks for the edit and recovery comparison."""

import json
from pathlib import Path
import tempfile
import unittest

from native_metrics import compare, measure


class NativeMetricsTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.seed(self.root)

    def phase(self, directory, name, digest, *, hit=False):
        def action(kind):
            return {"runner": "remote cache hit" if hit else "remote", "cacheHit": hit,
                    "mnemonic": kind, "executorHostname": "node-a"}

        rows = []
        if name != "noop":
            link = action("RuntimeNativeLink")
            link["actualOutputs"] = [{"path": "a/edit/libSystem.Native.so", "digest": {"hash": digest}}]
            archive = action("RuntimeNativeArchive")
            archive["actualOutputs"] = [{"path": "a/edit/libSystem.Native.a", "digest": {"hash": digest}}]
            rows.extend([archive, action("RuntimeNativeCompile")])
            if name in ("clean", "recover"):
                rows.append(action("MSBuildGraph"))
            rows.extend([action("RuntimeNativeCompile"), link, action("TestRunner"), action("TestRunner")])
        events = []
        for label in ["core", "web", "native_test", "stable", "control"]:
            cached = name in ("noop", "recover") or (name == "edit" and label in ("stable", "control"))
            events.append({"id": {"testSummary": {"label": "//native_probe:" + label}},
                           "testSummary": {"overallStatus": "PASSED", "totalRunCount": 1,
                                           "totalNumCached": int(cached)}})
        events += [
            {"finished": {"overallSuccess": True}},
            {"buildMetrics": {"timingMetrics": {"wallTimeInMs": "223", "criticalPathTime": "0.1s"},
                              "networkMetrics": {"systemNetworkStats": {"bytesSent": "27"}}}},
        ]
        for suffix, data in [("json", rows), ("bep", events)]:
            (directory / f"{name}.{suffix}").write_text("\n".join(map(json.dumps, data)))

    def seed(self, directory, digest="a" * 64):
        (directory / "edited.sha256.json").write_text(json.dumps([digest, digest]))
        self.phase(directory, "clean", "b" * 64)
        self.phase(directory, "noop", None)
        self.phase(directory, "edit", digest)
        self.phase(directory, "recover", digest, hit=True)

    def test_trace_counts_and_units(self):
        run = measure(self.root)
        self.assertEqual(len(run["edit"]["tests_rerun"]), 3)
        self.assertEqual(run["edit"]["executed"]["TestRunner"], 2)
        self.assertEqual(run["edit"]["host_network_bytes"], {"bytesSent": 27})
        self.assertEqual(run["edit"]["wall_ms"], 223)
        self.assertEqual(run["edit"]["critical_path"], "0.1s")
        self.assertEqual(run["edit"]["executor_ids"], {"node-a": 6})
        self.assertEqual(run["recover"]["executor_ids"], {})
        self.assertEqual(len(run["recover"]["tests_cached"]), 5)

    def test_cache_miss_or_wrong_bytes_on_recovery(self):
        for digest, hit in [("a" * 64, False), ("c" * 64, True)]:
            self.phase(self.root, "recover", digest, hit=hit)
            with self.assertRaisesRegex(ValueError, "cache-only"):
                measure(self.root)

    def test_failed_build(self):
        (self.root / "edit.bep").write_text('{"finished":{"overallSuccess":false}}')
        with self.assertRaisesRegex(ValueError, "successful BEP"):
            measure(self.root)

    def test_compare_rejects_different_bytes(self):
        other = self.root / "other"
        other.mkdir()
        self.seed(other, "c" * 64)
        with self.assertRaisesRegex(ValueError, "different products"):
            compare([("one", 1, self.root), ("two", 2, other)])

    def test_worker_provenance(self):
        self.assertEqual(compare([("two", 2, self.root)])["two"]["configured_remote_workers"], 2)
        with self.assertRaisesRegex(ValueError, "worker count"):
            compare([("local", 0, self.root)])

    def test_incomplete_recovery(self):
        for suffix in ("json", "bep"):
            (self.root / ("recover." + suffix)).unlink()
        with self.assertRaisesRegex(ValueError, "Incomplete"):
            measure(self.root)

    def test_vm_edit_and_revert(self):
        for suffix in ("json", "bep"):
            (self.root / ("recover." + suffix)).unlink()
        (self.root / "edited.sha256.json").write_text(json.dumps(["a" * 64]))
        for phase in ("clean", "noop", "edit", "revert"):
            digest = ("a" if phase == "edit" else "b") * 64
            self.phase(self.root, phase, digest)
            bep = self.root / (phase + ".bep")
            bep.write_text("\n".join(bep.read_text().splitlines()[-2:]))
            log = self.root / (phase + ".json")
            rows = [json.loads(row) for row in log.read_text().splitlines()]
            log.write_text("\n".join(json.dumps(row).replace("libSystem.Native.so", "libcoreclr.so")
                                     for row in rows if row["mnemonic"] in ("RuntimeNativeCompile", "RuntimeNativeLink")))
        self.assertEqual(measure(self.root)["revert"]["products"], {"libcoreclr.so": "b" * 64})
        log = self.root / "revert.json"
        log.write_text(log.read_text().replace("b" * 64, "a" * 64))
        with self.assertRaisesRegex(ValueError, "restore"):
            measure(self.root)
