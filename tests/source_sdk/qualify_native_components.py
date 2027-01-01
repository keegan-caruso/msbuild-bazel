"""Check a paired native component build and its effect on VMR runtime loading."""

import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import platform
import re
import shutil
import subprocess
import tarfile


@contextmanager
def selected_edit(component):
    # Object qualification finishes with a revert. Temporarily reapply its
    # recorded edit only to a disposable fixture still matching that revert.
    unit = {"jit": "abi.cpp", "coreclr": "array.cpp"}[component]
    package = Path(component + "_probe")
    selected = package / unit
    evidence = package / "evidence"
    expected, = json.loads((evidence / "edited.sha256.json").read_text())
    original = (Path("bazel-bin") / package / (component + "_objects") / "original" / unit).read_bytes()
    edited = (evidence / "edited.cpp").read_bytes()
    if selected.is_symlink() or selected.read_bytes() != original or original == edited:
        raise ValueError(f"Expected reverted {selected} from the object probe")
    selected.write_bytes(edited)
    try:
        yield expected
    finally:
        if selected.read_bytes() == edited:
            selected.write_bytes(original)


def declaration(producer, component, rid, baseline):
    if not re.fullmatch("[a-zA-Z0-9_-]+", producer):
        raise ValueError("Expected a producer repository name without @")
    layout = json.dumps(baseline or f"@{producer}//:layout")
    if component == "host":
        rule = "corehost_sdk"
        inputs = f'prepare = "@{producer}//:prepare", trace = "trace.c",'
    else:
        rule = "native_runtime_candidate"
        pair = f"//{component}_probe:{component}"
        inputs = f'component = "{component}", baseline = "{pair}_clean", edit = "{pair}_edit",'
    return f"""load("@rules_msbuild//msbuild/source_sdk:reassembly.bzl", "{rule}")
load("@rules_msbuild//msbuild/source_sdk:native_parity.bzl", "native_runtime_smoke")

{rule}(
    name = "runtime",
    sdk = {layout},
    controller = "@{producer}//:controller",
    rid = "{rid}",
    {inputs}
)

native_runtime_smoke(
    name = "check",
    sdk = {layout},
    runtime = ":runtime",
    component = "{component}",
    rid = "{rid}",
)
"""


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("producer")
    parser.add_argument("component", choices=["host", "jit", "coreclr"])
    parser.add_argument("--baseline", help="Optional native_sdk_baseline label")
    args, options = parser.parse_known_args()
    rid = "linux-" + {"aarch64": "arm64", "x86_64": "x64"}[platform.machine()]
    package = Path("verify_" + args.component)
    output = Path("bazel-bin") / package
    package.mkdir()
    (package / "BUILD.bazel").write_text(declaration(args.producer, args.component, rid, args.baseline))
    evidence = package / "evidence"
    evidence.mkdir()

    def build(target):
        log = (evidence / (target + ".json")).resolve()
        subprocess.run([
            os.environ.get("RULES_MSBUILD_BAZELISK", "bazelisk"), "--batch", "--ignore_all_rc_files",
            "build", *options, "--jobs=1", "--spawn_strategy=sandboxed", "--disk_cache=", "--remote_cache=",
            "--execution_log_json_file=" + str(log), f"//{package}:{target}",
        ], check=True, timeout=7200)

    if args.component == "host":
        change = package / "trace.c"
        change.touch()
        build("runtime_sources_clean")
        with tarfile.open(output / "runtime_sources/clean.tar") as source:
            original = source.extractfile("src/runtime/src/native/corehost/hostmisc/trace.c").read()
        if original.count(b"Tracing enabled @") != 1:
            raise ValueError("Missing trace.c probe point")
        change.write_bytes(original.replace(b"Tracing enabled @", b"RBE04 tracing enabled @"))
        build("check")
    else:
        with selected_edit(args.component) as digest:
            build("check")
            library = "libclrjit.so" if args.component == "jit" else "libcoreclr.so"
            if f"{digest}  shared/Microsoft.NETCore.App/11.0.1/{library}" not in (output / "check.txt").read_text().splitlines():
                raise ValueError(f"Runtime {library} differs from the independent edit")
    shutil.copyfile(output / "check.txt", evidence / "check.txt")
    print((output / "check.txt").read_text().strip())


if __name__ == "__main__":
    main()
