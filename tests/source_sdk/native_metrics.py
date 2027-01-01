"""Compare measured native edit loops from the Linux source SDK probes."""

import argparse
from collections import Counter
import json
from pathlib import Path
import re

from qualify_native_objects import LIBRARIES, records
from qualify_runtime_views import AFFECTED, TESTS, check_spawns


def summarize(directory, phase):
    events = records(directory / (phase + ".bep"))
    tests = {}
    metrics = None
    success = False
    for event in events:
        if "finished" in event:
            success = event["finished"].get("overallSuccess", False)
        if "buildMetrics" in event:
            metrics = event["buildMetrics"]
        if "testSummary" in event:
            label = event["id"]["testSummary"]["label"]
            result = event["testSummary"]
            if label in tests or result["overallStatus"] != "PASSED" or result["totalRunCount"] != 1:
                raise ValueError(f"{phase}: failed or repeated test {label}")
            tests[label] = result.get("totalNumCached", 0) == result["totalRunCount"]
    if not success or not metrics:
        raise ValueError(f"{phase}: missing successful BEP and build metrics")
    timing = metrics["timingMetrics"]
    network = metrics.get("networkMetrics", {}).get("systemNetworkStats", {})
    actions = Counter()
    cached = Counter()
    runners = Counter()
    executors = Counter()
    outputs = {}
    for row in records(directory / (phase + ".json")):
        if row.get("exitCode", 0):
            raise ValueError(f"{phase}: failed spawn")
        hit = row.get("cacheHit", False)
        kind = row["mnemonic"]
        (cached if hit else actions)[kind] += 1
        runners[row["runner"]] += 1
        if row.get("executorHostname") not in (None, "", "unknown") and not hit:
            executors[row["executorHostname"]] += 1
        if kind in ("RuntimeNativeLink", "RuntimeNativeArchive"):
            for output in row["actualOutputs"]:
                if "/edit/" in output["path"]:
                    name = Path(output["path"]).name
                    digest = output["digest"]["hash"]
                    if name in outputs or not re.fullmatch("[a-f0-9]{64}", digest):
                        raise ValueError(f"{phase}: duplicate product or invalid SHA-256 for {name}")
                    outputs[name] = digest
    # A test can spawn both the runner and an XML generator. Count labels from
    # the BEP and retain the unmodified spawn counts for action-level analysis.
    return {
        "wall_ms": int(timing["wallTimeInMs"]),
        "critical_path": timing.get("criticalPathTime"),
        "host_network_bytes": {key: int(network[key]) for key in ("bytesSent", "bytesRecv") if key in network},
        "executed": actions, "cache_hits": cached, "runners": runners,
        "executor_ids": executors, "products": outputs,
        "tests_cached": sorted(key for key in tests if tests[key]),
        "tests_rerun": sorted(key for key in tests if not tests[key]),
    }


def measure(directory):
    phases = {name: summarize(directory, name) for name in ("clean", "noop", "edit")}
    for name in ("revert", "recover"):
        if any((directory / (name + suffix)).exists() for suffix in (".bep", ".json")):
            phases[name] = summarize(directory, name)
    clean, edit = phases["clean"], phases["edit"]
    if clean["cache_hits"] or edit["cache_hits"] or not clean["executed"]["RuntimeNativeCompile"]:
        raise ValueError("Expected uncached clean and edit builds")
    if phases["noop"]["runners"] or phases["noop"]["tests_rerun"]:
        raise ValueError("No-op spawned actions")
    if edit["executed"]["MSBuildGraph"] or not edit["executed"]["RuntimeNativeCompile"]:
        raise ValueError("Expected an incremental native edit without managed compilation")
    receipt = json.loads((directory / "edited.sha256.json").read_text())
    products = edit["products"]
    runtime = set(products) == set(LIBRARIES)
    if runtime:
        affected = {"//native_probe:" + name for name in AFFECTED}
        tests = {"//native_probe:" + name for name in TESTS}
        if set(clean["tests_rerun"]) != tests or set(edit["tests_rerun"]) != affected:
            raise ValueError("Unexpected runtime test results")
        remote = "remote" in clean["runners"]
        for phase in phases:
            check_spawns(records(directory / (phase + ".json")), phase, remote, verbose=False,
                         stripped=bool(clean["executed"]["SourceSdkStripRuntime"]))
        expected = [products[name] for name in LIBRARIES]
    elif set(products) in ({"libclrjit.so"}, {"libcoreclr.so"}):
        tests = set()
        expected = list(products.values())
        counts = clean["executed"]
        if (counts["RuntimeNativeConfigure"] != 1 or counts["RuntimeNativeLink"] != 2
                or counts["RuntimeNativeCompile"] < 3):
            raise ValueError("Incomplete clean object build")
        for phase in ("edit", "revert"):
            if phase in phases and (phases[phase]["cache_hits"] or phases[phase]["executed"] !=
                                    Counter(RuntimeNativeCompile=1, RuntimeNativeLink=1)):
                raise ValueError(f"{phase}: expected one compile and link")
    else:
        raise ValueError("Unknown or incomplete edited products")
    for phase, row in phases.items():
        if set(row["tests_rerun"] + row["tests_cached"]) != tests:
            raise ValueError(f"{phase}: inconsistent test inventory")
    if ("recover" if runtime else "revert") not in phases:
        raise ValueError("Incomplete recovery or revert evidence")
    if expected != receipt or products.keys() != clean["products"].keys():
        raise ValueError("Native products disagree with the edit receipt or clean inventory")
    if any(value == clean["products"][name] for name, value in products.items()):
        raise ValueError("An edited product was unchanged")
    if "revert" in phases and phases["revert"]["products"] != clean["products"]:
        raise ValueError("Revert did not restore clean products")
    if "recover" in phases:
        recovered = phases["recover"]
        if (recovered["executed"] or recovered["tests_rerun"] or
                set(recovered["runners"]) != {"remote cache hit"} or recovered["products"] != products):
            raise ValueError("Expected cache-only recovery of the edited products")
    return phases


def compare(cases):
    results = {}
    baseline = None
    for name, workers, directory in cases:
        if not name or name in results:
            raise ValueError(f"Missing or duplicate case name: {name}")
        phases = measure(directory)
        runners = {runner for phase, row in phases.items() if phase != "recover" for runner in row["runners"]}
        allowed = {"remote"} if workers else {"linux-sandbox", "processwrapper-sandbox"}
        if workers < 0 or len(runners) != 1 or not runners <= allowed:
            raise ValueError(f"{name}: worker count inconsistent with execution runners")
        identity = [(phases[p]["products"], phases[p]["executed"]) for p in ("clean", "edit")]
        if baseline is not None and identity != baseline:
            raise ValueError(f"{name}: different products or actions across cases")
        results[name] = {"configured_remote_workers": workers, "phases": phases}
        baseline = identity
    return results


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--case", action="append", nargs=3, required=True,
                        metavar=("LABEL", "REMOTE_WORKERS", "EVIDENCE"))
    args = parser.parse_args()
    print(json.dumps(compare((label, int(workers), Path(folder)) for label, workers, folder in args.case), indent=2, sort_keys=True))
