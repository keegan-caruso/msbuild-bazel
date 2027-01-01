"""Regression checks for the edit and recovery comparison."""

import json
from pathlib import Path
import tempfile
import unittest

from native_metrics import compare, measure, summarize
from test_runtime_views import trace


class NativeMetricsTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.seed(self.root)

    def phase(self, directory, name, digest, *, hit=False):
        rows = []
        if name != "noop":
            runner = "remote cache hit" if hit else "remote"
            rows = trace(name, runner)
            if name != "edit":
                rows.extend(trace("edit", runner)[2:6])
            for row in rows:
                row.update(cacheHit=hit, executorHostname="node-a")
                if row["mnemonic"] in ("RuntimeNativeLink", "RuntimeNativeArchive"):
                    shared = row["mnemonic"] == "RuntimeNativeLink"
                    path = "a/edit/libSystem.Native." + ("so" if shared else "a")
                    value = digest if shared else ("d" if digest == "b" * 64 else "e") * 64
                    row["actualOutputs"] = [{"path": path, "digest": {"hash": value}}]
            rows.append(dict(mnemonic="TestRunner", runner=runner, cacheHit=hit, inputs=[],
                             commandArgs=["tool/generate-xml.sh"], targetLabel="//native_probe:core"))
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
        (directory / "edited.sha256.json").write_text(json.dumps([digest, "e" * 64]))
        self.phase(directory, "clean", "b" * 64)
        self.phase(directory, "noop", None)
        self.phase(directory, "edit", digest)
        self.phase(directory, "recover", digest, hit=True)

    def test_trace_counts_and_units(self):
        run = measure(self.root)
        self.assertEqual(len(run["edit"]["tests_rerun"]), 3)
        self.assertEqual(run["edit"]["executed"]["TestRunner"], 4)
        self.assertEqual(run["edit"]["host_network_bytes"], {"bytesSent": 27})
        self.assertEqual(run["edit"]["wall_ms"], 223)
        self.assertEqual(run["edit"]["critical_path"], "0.1s")
        self.assertEqual(run["edit"]["executor_ids"], {"node-a": 9})
        self.assertEqual(run["recover"]["executor_ids"], {})
        self.assertEqual(len(run["recover"]["tests_cached"]), 5)

    def test_cache_miss_or_wrong_bytes_on_recovery(self):
        for digest, hit in [("a" * 64, False), ("c" * 64, True)]:
            self.phase(self.root, "recover", digest, hit=hit)
            with self.assertRaisesRegex(ValueError, "cache-only|unexpected"):
                measure(self.root)

    def test_file_and_spawn_metrics(self):
        log = self.root / "edit.json"
        rows = [json.loads(line) for line in log.read_text().splitlines()]
        for row in rows:
            for item in row["inputs"]:
                item["digest"] = {"hash": "f" * 64, "sizeBytes": "23"}
        for row in rows[:2]:
            row["metrics"] = {"inputBytes": "54", "queueTime": "1.001s", "setupTime": "0.020s",
                              "executionWallTime": "0.300s"}
        log.write_text("\n".join(map(json.dumps, rows)))
        result = summarize(self.root, "edit")
        self.assertEqual(result["unique_file_bytes"], 23)
        self.assertEqual(result["spawn_totals"], {
            "declared_file_bytes": 23 * sum(len(row["inputs"]) for row in rows),
            "bazel_input_bytes": 108, "queue_ms": 2002, "setup_ms": 40, "execution_wall_ms": 600,
        })
        self.assertEqual(result["spawns_by_mnemonic"]["TestRunner"]["declared_file_bytes"], 92)
        self.assertEqual(summarize(self.root, "recover")["spawn_totals"], {})
        log.write_text(log.read_text().replace('"sizeBytes": "23"', '"sizeBytes": "21"', 1))
        with self.assertRaisesRegex(ValueError, "digest size"):
            summarize(self.root, "edit")

    def trial(self, path, placement, compression, *, jobs=2, action="b", received=800):
        path.mkdir(exist_ok=True)
        self.seed(path)
        sample = {
            "placement": placement, "compression": compression,
            "before": {"50051-rx": 100, "50051-tx": 11, "worker_cpu_usec": 60, "server_cpu_usec": 80},
            "after": {"50051-rx": received, "50051-tx": 31, "worker_cpu_usec": 70, "server_cpu_usec": 100},
        }
        (path / "worker-edit.json").write_text(json.dumps(sample))
        log = path / "edit.json"
        rows = [json.loads(line) for line in log.read_text().splitlines()]
        for index, row in enumerate(rows):
            row["executorHostname"] = f"worker-{index}"
            row["digest"] = {"hash": action * 64}
            row.setdefault("commandArgs", ["test-setup.sh"])
            for item in row["inputs"]:
                item["digest"] = {"hash": "d" * 64, "sizeBytes": "14"}
        log.write_text("\n".join(map(json.dumps, rows)))
        opts = [{"optionName": "jobs", "combinedForm": f"--jobs={jobs}"},
                {"optionName": "remote_download_outputs", "combinedForm": "--remote_download_outputs=toplevel"}]
        command = {"commandLineLabel": "canonical", "sections": [{"optionList": {"option": opts}}]}
        with (path / "edit.bep").open("a") as stream:
            stream.write("\n" + json.dumps({"structuredCommandLine": command}))

    def test_independent_worker_trials(self):
        other = self.root / "other"
        cases = [("base", 1, self.root), ("variant", 1, other)]
        self.trial(self.root, "near", "none")
        self.trial(other, "far", "none")
        result = compare(cases, "placement")["variant"]["worker_edit"]
        self.assertEqual(result, {"placement": "far", "compression": "none", "combined_bytes": 720,
                                  "received_bytes": 700, "sent_bytes": 20,
                                  "worker_cpu_usec": 10, "server_cpu_usec": 20})
        self.trial(other, "near", "zstd")
        self.assertEqual(compare(cases, "compression")["variant"]["worker_edit"]["compression"], "zstd")
        with self.assertRaisesRegex(ValueError, "controls"):
            compare([cases[0], ("variant", 2, other)], "compression")
        log = other / "edit.json"
        log.write_text(log.read_text().replace('"worker-1"', '"worker-0"'))
        with self.assertRaisesRegex(ValueError, "distinct executor"):
            compare(cases, "compression")
        for change in [dict(placement="far"), dict(jobs=3), dict(action="c"), dict(received=50),
                       dict(compression="none")]:
            self.trial(other, **({"placement": "near", "compression": "zstd"} | change))
            with self.assertRaises(ValueError):
                compare(cases, "compression")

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

    def test_reject_incomplete_test_logs(self):
        for phase in ("recover", "edit"):
            path = self.root / (phase + ".json")
            rows = path.read_text().splitlines()
            path.write_text("\n".join(row for row in rows if "TestRunner" not in row))
            with self.assertRaisesRegex(ValueError, "test counts"):
                measure(self.root)
            path.write_text("\n".join(rows))

    def test_reject_swapped_products(self):
        receipt = self.root / "edited.sha256.json"
        receipt.write_text(json.dumps(json.loads(receipt.read_text())[::-1]))
        with self.assertRaisesRegex(ValueError, "receipt"):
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
            link = {"mnemonic": "RuntimeNativeLink", "runner": "processwrapper-sandbox",
                    "actualOutputs": [{"path": "a/edit/libcoreclr.so", "digest": {"hash": digest}}]}
            compile_row = {"mnemonic": "RuntimeNativeCompile", "runner": "processwrapper-sandbox"}
            rows = [] if phase == "noop" else [compile_row, link]
            if phase == "clean":
                rows += [compile_row, compile_row, dict(compile_row, mnemonic="RuntimeNativeConfigure"),
                         dict(link, actualOutputs=[])]
            log.write_text("\n".join(map(json.dumps, rows)))
        self.assertEqual(measure(self.root)["revert"]["products"], {"libcoreclr.so": "b" * 64})
        log = self.root / "revert.json"
        valid = log.read_text()
        for invalid, error in [(valid.replace("b" * 64, "a" * 64), "restore"),
                               (valid.replace("processwrapper-sandbox", "local"), "worker count"),
                               (valid + "\n" + json.dumps(compile_row), "one compile")]:
            log.write_text(invalid)
            with self.assertRaisesRegex(ValueError, error):
                compare([("local", 0, self.root)])
