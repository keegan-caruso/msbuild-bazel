"""Check the local System.Native edit loop in a fresh Linux VMR consumer."""

from collections import Counter
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import subprocess
import sys
import tarfile


PACKAGE = Path("native_probe")
BIN = Path("bazel-bin") / PACKAGE
EVIDENCE = PACKAGE / "evidence"
LIBRARIES = ["libSystem.Native.so", "libSystem.Native.a"]


def declare(producer):
    if not re.fullmatch("[a-zA-Z0-9_-]+", producer):
        raise ValueError("Expected an SDK repository name without @")
    arch = {"aarch64": "arm64", "x86_64": "x64"}[platform.machine()]
    PACKAGE.mkdir()  # Refuse to overwrite an earlier probe.
    EVIDENCE.mkdir()
    (PACKAGE / "BUILD.bazel").write_text(f"""
load("@rules_msbuild//msbuild/source_native:system_native.bzl", "system_native_objects")
load("@rules_msbuild//msbuild/source_sdk:reassembly.bzl", "system_native_sdk")

system_native_objects(
    name = "native",
    prepare = "@{producer}//:prepare",
    controller = "@{producer}//:controller",
    rid = "linux-{arch}",
    pal_time = "pal_time.c",
)
system_native_sdk(
    name = "reference",
    prepare = "@{producer}//:prepare",
    sdk = "@{producer}//:layout",
    controller = "@{producer}//:controller",
    rid = "linux-{arch}",
    pal_time = "pal_time.c",
)
""")


def records(path):
    data = path.read_text()
    decoder = json.JSONDecoder()
    offset = 0
    while offset < len(data):
        if data[offset].isspace():
            offset += 1
            continue
        row, offset = decoder.raw_decode(data, offset)
        yield row


def build(phase, options, *targets):
    log = EVIDENCE / (phase + ".json")
    subprocess.run([
        os.environ.get("RULES_MSBUILD_BAZELISK", "bazelisk"), "--batch", "--ignore_all_rc_files",
        "build", "--jobs=2", *options, "--spawn_strategy=sandboxed", "--disk_cache=", "--remote_cache=",
        "--execution_log_json_file=" + str(log.resolve()), *[f"//{PACKAGE}:{target}" for target in targets],
    ], check=True)
    rows = list(records(log))
    counts = Counter(row["mnemonic"] for row in rows)
    print(phase, dict(counts), flush=True)
    if phase == "clean":
        if (counts["RuntimeNativeConfigure"] != 1 or counts["RuntimeNativeArchive"] != 3
                or counts["RuntimeNativeLink"] != 2 or counts["RuntimeNativeCompile"] < 5):
            raise ValueError(f"Incomplete clean build: {counts}")
        for row in rows:
            if row["mnemonic"] != "RuntimeNativeCompile":
                continue
            sources = [item["path"] for item in row["inputs"] if item["path"].endswith((".c", ".tar"))]
            if len(sources) != 1 or not sources[0].endswith(".c"):
                raise ValueError(f"Expected one source per compile: {sources}")
    if phase == "noop" and rows:
        raise ValueError("No-op ran actions")
    if phase in ("edit", "revert"):
        expected = Counter(RuntimeNativeCompile=2, RuntimeNativeArchive=1, RuntimeNativeLink=1)
        outputs = {p.split("/native_objects/")[-1] for row in rows for p in row["listedOutputs"]}
        if counts != expected or outputs != {
            "edit/objects/shared/pal_time.c.o", "edit/objects/static/pal_time.c.o",
            "edit/libSystem.Native.so", "edit/libSystem.Native.a",
        }:
            raise ValueError(f"Unexpected {phase} actions: {outputs}")
        for row in rows:
            if row["mnemonic"] == "RuntimeNativeCompile":
                paths = [item["path"] for item in row["inputs"]]
                if [p for p in paths if p.endswith((".c", ".tar"))] != ["native_probe/pal_time.c"]:
                    raise ValueError(f"Unexpected compile inputs: {paths}")
                if not any(p.endswith("/Common/pal_config.h") for p in paths):
                    raise ValueError(f"Missing generated header: {paths}")


def hashes(directory):
    return [hashlib.sha256((BIN / directory / name).read_bytes()).hexdigest() for name in LIBRARIES]


def pal_time_inputs():
    with tarfile.open(BIN / "reference_sources/clean.tar") as source:
        original = source.extractfile("src/runtime/src/native/libs/System.Native/pal_time.c").read()
    changed = original.replace(b"return minipal_lowres_ticks();", b"return minipal_lowres_ticks() + 1;")
    if changed == original:
        raise ValueError("Pinned pal_time.c edit point missing")
    return original, changed


def main(producer, *options):
    declare(producer)
    selected = PACKAGE / "pal_time.c"
    selected.touch()
    build("reference", options, "reference_clean", "reference_sources_clean")
    original, changed = pal_time_inputs()
    clean = hashes("reference_clean.generated")
    for phase in ["clean", "noop", "edit", "revert"]:
        if phase != "noop":
            selected.write_bytes(changed if phase == "edit" else original)
        build(phase, options, "native_clean", "native_edit")
        expected = clean
        if phase == "edit":
            build("reference-edit", options, "reference_edit")
            expected = hashes("reference_edit.generated")
            if any(a == b for a, b in zip(expected, clean)):
                raise ValueError("The reference edit did not change both libraries")
        actual = hashes("native_objects/edit")
        print(phase, actual, flush=True)
        if hashes("native_objects/clean") != clean or actual != expected:
            raise ValueError(f"{phase} parity failed, expected {expected}")


if __name__ == "__main__":
    main(*sys.argv[1:])
