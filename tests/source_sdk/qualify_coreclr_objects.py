"""Exercise the per-object JIT or VM edit loop in a disposable source SDK consumer."""

from collections import Counter
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import subprocess
import sys

from qualify_native_objects import records


COMPONENTS = {
    "jit": ("libclrjit.so", "abi.cpp", b"return m_register != REG_NA;"),
    "coreclr": ("libcoreclr.so", "array.cpp", b"switch (GetArrayFuncIndex())"),
}


def main(producer, component, *options):
    if not re.fullmatch("[a-zA-Z0-9_-]+", producer):
        raise ValueError("Expected an SDK repository name without @")
    arch = {"aarch64": "arm64", "x86_64": "x64"}[platform.machine()]
    library, unit, marker = COMPONENTS[component]
    package = Path(component + "_probe")
    package.mkdir()
    evidence = package / "evidence"
    evidence.mkdir()
    products = Path("bazel-bin") / package / (component + "_objects")
    selected = package / unit
    selected.touch()
    (package / "BUILD.bazel").write_text(f"""
load("@rules_msbuild//msbuild/source_native:coreclr.bzl", "coreclr_objects")

coreclr_objects(
    name = "{component}",
    prepare = "@{producer}//:prepare",
    controller = "@{producer}//:controller",
    rid = "linux-{arch}",
    component = "{component}",
    replacement = "{unit}",
    visibility = ["//visibility:public"],
)
""")

    def build(phase, *targets):
        log = evidence / (phase + ".json")
        subprocess.run([
            os.environ.get("RULES_MSBUILD_BAZELISK", "bazelisk"), "--batch", "--ignore_all_rc_files",
            "build", "--jobs=2", *options, "--spawn_strategy=sandboxed", "--disk_cache=", "--remote_cache=",
            "--execution_log_json_file=" + str(log.resolve()),
            "--build_event_json_file=" + str(log.with_suffix(".bep").resolve()),
            *[f"//{package}:{component}_{target}" for target in targets],
        ], check=True)
        rows = list(records(log))
        counts = Counter(row["mnemonic"] for row in rows)
        print(component, phase, dict(counts), flush=True)
        if phase == "clean":
            if (counts["RuntimeNativeConfigure"] != 1 or counts["RuntimeNativeCompile"] < 3
                    or counts["RuntimeNativeLink"] != 2):
                raise ValueError(f"Incomplete clean build: {counts}")
        if phase == "noop" and rows:
            raise ValueError("No-op ran actions")
        if phase in ("edit", "revert"):
            if counts != Counter(RuntimeNativeCompile=1, RuntimeNativeLink=1):
                raise ValueError(f"Unexpected {phase} actions: {counts}")
            compile_unit = next(row for row in rows if row["mnemonic"] == "RuntimeNativeCompile")
            paths = [item["path"] for item in compile_unit["inputs"]]
            if str(selected) not in paths or not any(p.endswith(".pch.tar") for p in paths):
                raise ValueError(f"Missing edit or precompiled header: {paths}")
            if any(p.endswith(("/source", "/sources.tar", "/runtime.tar")) for p in paths):
                raise ValueError(f"Unexpected original source or archive: {paths}")

    def digest(kind):
        with (products / kind / library).open("rb") as stream:
            return hashlib.file_digest(stream, "sha256").hexdigest()

    build("original", "original")
    original = (products / "original" / unit).read_bytes()
    if marker not in original:
        raise ValueError(f"Expected {unit} edit point missing")
    # Change actual executable code without changing the method's result.
    changed = original.replace(marker, b'__asm__ __volatile__("nop");\n    ' + marker, 1)
    (evidence / "edited.cpp").write_bytes(changed)
    for phase in ["clean", "noop", "edit", "revert"]:
        if phase != "noop":
            selected.write_bytes(changed if phase == "edit" else original)
        build(phase, "clean", "edit")
        if phase in ("clean", "edit"):
            build("reference_" + phase, "reference_" + phase)
        clean = digest("reference_clean")
        expected = digest("reference_edit") if phase == "edit" else clean
        actual = digest("edit")
        print(phase, clean, expected, actual, flush=True)
        if digest("clean") != clean or actual != expected or (phase == "edit" and actual == clean):
            raise ValueError(f"{component} {phase} parity failed")
        if phase == "edit":
            (evidence / "edited.sha256.json").write_text(json.dumps([actual]) + "\n")


if __name__ == "__main__":
    main(*sys.argv[1:])
