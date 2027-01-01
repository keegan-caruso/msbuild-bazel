"""Compare measured native edit loops from the Linux source SDK probes."""

import argparse
from collections import Counter, defaultdict
import json
from pathlib import Path
import re

from qualify_native_objects import LIBRARIES, records
from qualify_runtime_views import AFFECTED, TESTS, check_spawns


def spawn_metrics(row, totals, unique):
    # Bazel's remote inputBytes and the bytes of the enumerated files differ.
    # Preserve both, including repeated file contents at different paths.
    metrics = row.get("metrics", {})
    if "inputBytes" in metrics:
        totals["bazel_input_bytes"] += int(metrics["inputBytes"])
    for field, key in [("queueTime", "queue_ms"), ("setupTime", "setup_ms"),
                       ("executionWallTime", "execution_wall_ms")]:
        if field in metrics:
            totals[key] += round(float(metrics[field].removesuffix("s")) * 1000)
    for item in row.get("inputs", []):
        digest = item.get("digest")
        if not digest:
            if not item.get("symlinkTargetPath"):
                totals["unknown_files"] += 1
            continue
        size = int(digest["sizeBytes"])
        if not re.fullmatch("[a-f0-9]{64}", digest["hash"]):
            raise ValueError("Invalid input SHA-256")
        if size < 0 or unique.setdefault(digest["hash"], size) != size:
            raise ValueError("Inconsistent input digest size")
        totals["declared_file_bytes"] += size


def summarize(directory, phase):
    events = records(directory / (phase + ".bep"))
    tests = {}
    metrics = None
    success = False
    policy = []
    for event in events:
        command = event.get("structuredCommandLine", {})
        if command.get("commandLineLabel") == "canonical":
            policy = [opt["combinedForm"] for section in command["sections"]
                      for opt in section.get("optionList", {}).get("option", [])
                      if opt.get("optionName") in ("jobs", "remote_download_outputs", "remote_download_regex")]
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
    unique = {}
    by_kind = defaultdict(Counter)
    for row in records(directory / (phase + ".json")):
        if row.get("exitCode", 0):
            raise ValueError(f"{phase}: failed spawn")
        hit = row.get("cacheHit", False)
        kind = row["mnemonic"]
        (cached if hit else actions)[kind] += 1
        runners[row["runner"]] += 1
        if not hit:
            spawn_metrics(row, by_kind[kind], unique)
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
    totals = Counter()
    for values in by_kind.values():
        totals.update(values)
    return {
        "wall_ms": int(timing["wallTimeInMs"]),
        "bazel_cpu_ms": int(timing["cpuTimeInMs"]) if "cpuTimeInMs" in timing else None,
        "execution_policy": policy,
        "spawn_totals": totals, "spawns_by_mnemonic": by_kind,
        "unique_file_bytes": None if totals["unknown_files"] else sum(unique.values()),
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


def worker_edit(directory):
    """Read independent worker-side counter samples spanning the edit only."""
    data = json.loads((directory / "worker-edit.json").read_text())
    if (not isinstance(data["placement"], str) or not data["placement"].strip()
            or data["compression"] not in ("none", "zstd")):
        raise ValueError("Expected worker placement and compression")
    result = {key: data[key] for key in ("placement", "compression")}
    for key, label in [("50051-rx", "received_bytes"), ("50051-tx", "sent_bytes"),
                       ("worker_cpu_usec", "worker_cpu_usec"), ("server_cpu_usec", "server_cpu_usec")]:
        start, end = data["before"][key], data["after"][key]
        if type(start) is not int or type(end) is not int or not 0 <= start < end:
            raise ValueError(f"Invalid edit counters for {key}")
        result[label] = end - start
    result["combined_bytes"] = result["received_bytes"] + result["sent_bytes"]
    return result


def edit_actions(directory):
    # Test XML generators consume timing-dependent logs. Their spawn counts
    # are checked separately. Compare the underlying test action digests.
    actions = Counter()
    for row in records(directory / "edit.json"):
        if row["mnemonic"] == "TestRunner" and row.get("commandArgs", [""])[0].endswith("/generate-xml.sh"):
            continue
        digest = row.get("digest", {}).get("hash", "")
        if not re.fullmatch("[a-f0-9]{64}", digest):
            raise ValueError("Missing remote edit action digest")
        actions[digest] += 1
    return actions


def compare(cases, vary=None):
    results = {}
    baseline = None
    variants = set()
    for name, workers, directory in cases:
        if not name or name in results:
            raise ValueError(f"Missing or duplicate case name: {name}")
        phases = measure(directory)
        runners = {runner for phase, row in phases.items() if phase != "recover" for runner in row["runners"]}
        allowed = {"remote"} if workers else {"linux-sandbox", "processwrapper-sandbox"}
        if workers < 0 or len(runners) != 1 or not runners <= allowed:
            raise ValueError(f"{name}: worker count inconsistent with execution runners")
        identity = [(phases[p]["products"], phases[p]["executed"]) for p in ("clean", "edit")]
        trial = {"configured_remote_workers": workers, "phases": phases}
        if vary:
            edit = phases["edit"]
            if (not workers or not edit["unique_file_bytes"] or not edit["tests_rerun"]
                    or not {"--jobs", "--remote_download_outputs"} <= {
                        flag.split("=")[0] for flag in edit["execution_policy"]}):
                raise ValueError("Expected complete remote edit evidence")
            if len(edit["executor_ids"]) != sum(edit["executed"].values()):
                raise ValueError("Expected a distinct executor for each edit spawn")
            sample = worker_edit(directory)
            trial["worker_edit"] = sample
            variants.add(sample[vary])
            fixed = "placement" if vary == "compression" else "compression"
            identity.extend([workers, sample[fixed], edit["execution_policy"], edit_actions(directory)])
        if baseline is not None and identity != baseline:
            raise ValueError(f"{name}: different products, actions or controls across cases")
        results[name] = trial
        baseline = identity
    if vary and len(variants) < 2:
        raise ValueError(f"Expected at least two values for {vary}")
    return results


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--case", action="append", nargs=3, required=True,
                        metavar=("LABEL", "REMOTE_WORKERS", "EVIDENCE"))
    parser.add_argument("--vary", choices=["placement", "compression"],
                        help="Compare remote runtime edits using worker-edit.json from each case")
    args = parser.parse_args()
    cases = ((label, int(workers), Path(folder)) for label, workers, folder in args.case)
    print(json.dumps(compare(cases, args.vary), indent=2, sort_keys=True))
