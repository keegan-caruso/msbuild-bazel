"""Qualify a controlled System.Native edit against two independent VMR builds."""

import argparse
from collections import Counter
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import shutil
import subprocess
import tarfile

from qualify_native_objects import LIBRARIES, records


PACKAGE = Path("installer_probe")
BIN = Path("bazel-bin") / PACKAGE
EVIDENCE = PACKAGE / "evidence"
PHASES = ("prepare", "candidate", "relinked", "fresh", "compare")
SOURCE = "src/runtime/src/native/libs/System.Native/pal_time.c"


def declaration(producer, rid, baseline):
    if not re.fullmatch("[a-zA-Z0-9_-]+", producer):
        raise ValueError("Expected the SDK repository name without @")
    layout = baseline or f"@{producer}//:layout"
    return f"""load("@rules_msbuild//msbuild/source_sdk:native_parity.bzl", "system_native_parity")
load("@rules_msbuild//msbuild/source_sdk:reassembly.bzl", "system_native_sdk")

system_native_sdk(
    name = "runtime",
    sdk = {json.dumps(layout)},
    prepare = "@{producer}//:prepare",
    controller = "@{producer}//:controller",
    pal_time = "pal_time.c",
    rid = "{rid}",
)

system_native_parity(
    name = "parity",
    diagnostic = ":runtime_diagnostic",
    prepare = "@{producer}//:prepare",
    controller = "@{producer}//:controller",
    pal_time = "pal_time.c",
    rid = "{rid}",
)
"""


def build(phase, options, *targets):
    log = EVIDENCE / (phase + ".json")
    command = [
        os.environ.get("RULES_MSBUILD_BAZELISK", "bazelisk"), "--batch", "--ignore_all_rc_files",
        "build", *options, "--jobs=1", "--spawn_strategy=sandboxed", "--disk_cache=", "--remote_cache=",
        "--execution_log_json_file=" + str(log.resolve()), *[f"//{PACKAGE}:{target}" for target in targets],
    ]
    print(phase, *command, flush=True)
    subprocess.run(command, check=True, timeout=7200)
    counts = Counter(row["mnemonic"] for row in records(log))
    print(phase, dict(counts), flush=True)
    return counts


def prepare(options):
    selected = PACKAGE / "pal_time.c"
    selected.touch()
    build("sources", options, "runtime_sources_clean", "runtime_clean")
    with tarfile.open(BIN / "runtime_sources/clean.tar") as source:
        original = source.extractfile(SOURCE).read()
    needle = b"return minipal_lowres_ticks();"
    if original.count(needle) != 1:
        raise ValueError("Pinned pal_time.c edit point missing")
    selected.write_bytes(original.replace(needle, b"return minipal_lowres_ticks() + 1;"))
    build("prepare", options, "runtime_edit", "parity_components")
    hashes = {}
    for name in LIBRARIES:
        pair = [hashlib.sha256((BIN / f"runtime_{kind}.generated" / name).read_bytes()).hexdigest()
                for kind in ["clean", "edit"]]
        if pair[0] == pair[1]:
            raise ValueError(f"Native edit did not change {name}")
        hashes[name] = pair
    (EVIDENCE / "libraries.json").write_text(json.dumps(hashes, indent=2) + "\n")
    shutil.copyfile(selected, EVIDENCE / "pal_time.c")


def qualify(phase, options, rid):
    if phase == "prepare":
        prepare(options)
    elif phase == "candidate":
        build(phase, options, "runtime")
        runtime = BIN / "runtime"
        subprocess.run([runtime / "dotnet", "--list-runtimes"], check=True, env={"DOTNET_ROOT": str(runtime.resolve())})
    elif phase in ("relinked", "fresh"):
        counts = build(phase, options, "parity_" + phase)
        required = ["SourceSdkBuild"] if phase == "fresh" else [
            "SourceSdkComponentRuntime", "SourceSdkComponentCompiler", "SourceSdkComponentAspnetcore", "SourceSdkAssemble",
        ]
        if any(counts[name] != 1 for name in required):
            raise ValueError(f"Expected independent {phase} build, got {counts}. Use a fresh workspace and output base.")
    else:
        for prerequisite in PHASES[:-1]:
            if not (EVIDENCE / (prerequisite + ".ok")).exists():
                raise ValueError("Run missing phase " + prerequisite)
        counts = build("compare", options, "parity")
        if counts["SourceSdkNativeParity"] != 1:
            raise ValueError("Expected a fresh installer comparison")
        shutil.copyfile(BIN / "parity.txt", EVIDENCE / "parity.txt")
        print(rid, (BIN / "parity.txt").read_text().strip())
    (EVIDENCE / (phase + ".ok")).touch()


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("producer")
    parser.add_argument("--phase", choices=(*PHASES, "all"), default="all")
    parser.add_argument("--baseline", help="Optional native_sdk_baseline target, e.g. //:baseline")
    args, options = parser.parse_known_args()
    rid = "linux-" + {"aarch64": "arm64", "x86_64": "x64"}[platform.machine()]
    build_file = PACKAGE / "BUILD.bazel"
    text = declaration(args.producer, rid, args.baseline)
    if args.phase in ("prepare", "all"):
        PACKAGE.mkdir()
        EVIDENCE.mkdir()
        build_file.write_text(text)
    elif build_file.read_text() != text or not (EVIDENCE / "prepare.ok").exists():
        raise ValueError("Run prepare first with the same worker and baseline")
    for phase in PHASES if args.phase == "all" else [args.phase]:
        qualify(phase, options, rid)


if __name__ == "__main__":
    main()
