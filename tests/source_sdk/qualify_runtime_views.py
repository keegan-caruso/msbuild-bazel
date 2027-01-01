"""Exercise a real System.Native edit against a fixed compiler on Debian 13."""

import argparse
from collections import Counter
import json
import os
from pathlib import Path
import platform
import re
import shutil
from string import Template
import subprocess
import tempfile

from qualify_native_objects import EVIDENCE, PACKAGE, declare, hashes, pal_time_inputs, records

AFFECTED = {"core", "web", "native_test"}
TESTS = AFFECTED | {"control", "stable"}
FIXTURE = Path(__file__).with_name("runtime_views")


def check_inputs(name, paths):
    if any(p.endswith(".dbg") for p in paths):
        raise ValueError(f"{name}: debugger files leaked into execution")
    if name in ("core", "web"):
        web = any("/shared/Microsoft.AspNetCore.App/" in p for p in paths)
        if web != (name == "web") or not any("/shared/Microsoft.NETCore.App/" in p for p in paths):
            raise ValueError(f"{name}: wrong shared frameworks")
        if any(part in p for p in paths for part in ("/sdk/", "/packs/", "/templates/")):
            raise ValueError(f"{name}: leaked compiler inputs")
    else:
        expected = {"native_test": ["libSystem.Native.so"], "control": ["libclrjit.so"], "stable": []}
        libraries = [p.split("/")[-1] for p in paths if "/native_probe/view_" in p]
        if libraries != expected.get(name):
            raise ValueError(f"{name}: unexpected candidate libraries {libraries}")


def check_spawns(rows, phase, remote, *, verbose=True, stripped=False):
    recover = phase == "recover"
    runner = "remote cache hit" if recover else "remote" if remote else "linux-sandbox"
    counts = Counter()
    tested = Counter()
    failures = []
    for row in rows:
        kind = row["mnemonic"]
        counts[kind] += 1
        if row["runner"] != runner or row.get("cacheHit", False) != recover:
            raise ValueError(f"{phase}: unexpected {kind} runner or status: {row['runner']}")
        if row.get("exitCode", 0):
            failures.append((kind, row["targetLabel"], row["exitCode"]))
        if kind == "MSBuildGraph":
            if not any("/packs/Microsoft.NETCore.App.Ref/" in f["path"] and
                       f["path"].endswith("/System.Runtime.dll") for f in row["inputs"]):
                raise ValueError("Missing compiler reference pack")
        if kind == "TestRunner":
            name = row["targetLabel"].split(":")[-1]
            paths = [f["path"] for f in row["inputs"] if ".runfiles/" in f["path"]]
            if not paths and row.get("commandArgs", [""])[0].endswith("/generate-xml.sh"):
                continue
            if phase != "missing":
                check_inputs(name, paths)
            tested[name] += 1
    if verbose:
        print(phase, runner, dict(counts), sorted(tested), flush=True)
    if phase == "missing":
        if failures != [("TestRunner", "//native_probe:missing", 1)] or tested != Counter(missing=1):
            raise ValueError("Expected only the missing-library test to fail")
        return
    if failures:
        raise ValueError(f"{phase}: failed actions {failures}")
    if phase == "noop":
        if counts:
            raise ValueError("No-op ran actions")
        return
    if phase == "sources":
        if counts["SourceSdkNativeSources"] != 1:
            raise ValueError("Expected a fresh source projection")
        return
    edited = phase == "edit"
    if tested != Counter(AFFECTED if edited else TESTS):
        raise ValueError(f"{phase}: unexpected test counts {tested}")
    if counts["MSBuildGraph"] != (0 if edited else 1):
        raise ValueError(f"{phase}: unexpected managed compilation")
    if counts["SourceRuntimeLibrary"] or counts["SourceRuntimeParts"] != (0 if edited else 1):
        raise ValueError(f"{phase}: expected direct libraries and a stable JIT")
    if counts["SourceSdkNativeEdit"] or counts["SourceRuntimeLayout"] or counts["SourceRuntimeFramework"] != 2:
        raise ValueError(f"{phase}: expected only the two framework views")
    expected_strips = 1 if edited else 6  # edited library, muxer, resolver, JIT and both frameworks
    if counts["SourceSdkRuntimeSymbols"] or counts["SourceSdkStripRuntime"] != (expected_strips if stripped else 0):
        raise ValueError(f"{phase}: unexpected symbol or strip actions")
    if edited:
        # TestRunner can also include separate XML generation spawns.
        del counts["TestRunner"]
        expected = Counter(RuntimeNativeCompile=2, RuntimeNativeArchive=1, RuntimeNativeLink=1,
                           SourceRuntimeFramework=2)
        if stripped:
            expected["SourceSdkStripRuntime"] = 1
        if counts != expected:
            raise ValueError(f"Unexpected edit actions: {counts}")


def options(args, phase):
    flags = [f"--jobs={args.jobs}", "--lockfile_mode=" + args.lockfile_mode,
             "--disk_cache=", "--remote_max_connections=4", "--remote_cache_async=false",
             "--remote_download_outputs=toplevel", "--remote_timeout=7200",
             "--remote_cache=" + args.cache, "--noremote_local_fallback"]
    if args.repository_cache:
        flags += ["--repository_cache=" + args.repository_cache, "--repo_contents_cache="]
    if phase == "recover":
        flags += ["--experimental_remote_require_cached", "--noremote_upload_local_results",
                  "--remote_executor=", "--spawn_strategy=linux-sandbox"]
    else:
        flags += ["--noremote_accept_cached"]
        if args.executor:
            if args.remote_download_regex:
                flags.append("--remote_download_regex=" + args.remote_download_regex)
            flags += ["--remote_executor=" + args.executor, "--spawn_strategy=remote",
                      "--noremote_upload_local_results"]
        else:
            flags += ["--spawn_strategy=linux-sandbox"]
    return flags


def run(args, base, phase):
    source = phase == "sources"
    targets = ["reference_sources_clean"] if source else ["native_edit", *sorted(TESTS)]
    if phase == "missing":
        targets = ["missing"]
    prefix = EVIDENCE.resolve() / phase
    trace = prefix.with_suffix(".json")
    command = [os.environ.get("RULES_MSBUILD_BAZELISK", "bazelisk"), "--batch", "--ignore_all_rc_files",
               "--host_jvm_args=-Xmx1400m", "--output_base=" + base, "build" if source else "test",
               "--extra_toolchains=@stable//:all",
               "--execution_log_json_file=" + str(trace), "--profile=" + str(prefix) + ".profile.gz",
               "--build_event_json_file=" + str(prefix) + ".bep", *options(args, phase)]
    if not source:
        command.append("--test_output=all")
        if not args.executor:
            command.append("--local_test_jobs=1")
    log = prefix.with_suffix(".log")
    with log.open("w") as stream:
        result = subprocess.run(command + [f"//{PACKAGE}:{name}" for name in targets],
                                stdout=stream, stderr=subprocess.STDOUT)
    text = log.read_text()
    if phase == "missing":
        if result.returncode == 3 and "Missing declared probe.so" in text:
            check_spawns(records(trace), phase, bool(args.executor))
            return
        raise ValueError("Missing library did not fail as expected")
    if result.returncode or "WARNING: Remote Cache:" in text:
        print(text[-4000:], flush=True)
        raise ValueError(f"Failed {phase}, see {log}")
    check_spawns(records(trace), phase, bool(args.executor), stripped=args.strip_runtime)
    if phase not in ("sources", "noop"):
        shared, static = hashes("native_objects/edit")
        kind = "SourceSdkStripRuntime" if args.strip_runtime else "SourceRuntimeParts"
        outputs = {Path(item["path"]).name: item["digest"]["hash"]
                   for row in records(trace) if row["mnemonic"] == kind for item in row["actualOutputs"]
                   if item["path"].endswith(("/libclrjit.so", "/libSystem.Native.so"))}
        loaded = outputs["libSystem.Native.so"] if args.strip_runtime else shared
        for mode in ("core", "web", "native"):
            if f"runtime-probe {mode} {loaded}" not in text:
                raise ValueError(f"{phase}: {mode} did not use {loaded}")
        if phase in ("clean", "recover"):
            jit = outputs["libclrjit.so"]
            if f"runtime-probe jit {jit}" not in text:
                raise ValueError(f"{phase}: control did not load the baseline JIT {jit}")
        print(phase, shared, static, flush=True)
        return [shared, static]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("phase", choices=["seed", "recover"])
    parser.add_argument("producer")
    parser.add_argument("--layout")
    parser.add_argument("--strip-runtime", action="store_true", help="Strip only execution inputs on the pinned Debian worker")
    parser.add_argument("--cache", required=True)
    parser.add_argument("--repository-cache")
    parser.add_argument("--executor")
    parser.add_argument("--remote-download-regex", help="Also download matching outputs during remote seed")
    parser.add_argument("--jobs", type=int, default=2)
    parser.add_argument("--lockfile-mode", "--lockfile_mode", choices=["off", "update", "error"], default="off")
    args = parser.parse_args()
    if args.jobs < 1:
        parser.error("Expected a positive job limit")
    if args.phase == "recover" and args.executor:
        parser.error("Recovery requires the cache alone")
    if args.remote_download_regex and not args.executor:
        parser.error("--remote-download-regex requires a remote seed with --executor")
    selected = PACKAGE / "pal_time.c"
    receipt = EVIDENCE / "edited.sha256.json"
    with tempfile.TemporaryDirectory(prefix="runtime-views-") as base:
        if args.phase == "recover":
            actual = run(args, base, "recover")
            if actual != json.loads(receipt.read_text()):
                raise ValueError("Recovered products differ")
            return
        layout = args.layout or f"@{args.producer}//:layout"
        if not re.fullmatch(r"(@[\w-]+)?//[\w/.-]*:[\w.-]+", layout):
            parser.error("Expected a fully qualified SDK layout label")
        declare(args.producer)
        rid = {"aarch64": "linux-arm64", "x86_64": "linux-x64"}[platform.machine()]
        with (PACKAGE / "BUILD.bazel").open("a") as build:
            template = Template((FIXTURE / "BUILD.bazel.in").read_text())
            build.write(template.substitute(
                producer=args.producer, rid=rid, layout=layout,
                runtime="stripped" if args.strip_runtime else "candidate",
            ))
        for name in ["RuntimeProbe.csproj", "Program.cs"]:
            shutil.copyfile(FIXTURE / name, PACKAGE / name)
        selected.touch()
        run(args, base, "sources")
        original, changed = pal_time_inputs()
        selected.write_bytes(original)
        clean = run(args, base, "clean")
        run(args, base, "noop")
        selected.write_bytes(changed)
        edited = run(args, base, "edit")
        if any(a == b for a, b in zip(clean, edited)):
            raise ValueError("Expected both native products to change")
        run(args, base, "missing")
        receipt.write_text(json.dumps(edited) + "\n")


if __name__ == "__main__":
    main()
