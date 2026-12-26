"""Run the small graph acceptance slices, keeping logs outside the repository."""
import argparse
import os
from pathlib import Path
import subprocess
import sys

from fixture_host import bazel_environment, bazel_startup

ROOT = Path(__file__).resolve().parents[2]
DIRECT = ["qualify", "sandbox_inputs", "runfiles", "design_time", "reviewed_dependencies",
          "source_groups", "output_ownership", "signing", "private_assets", "packaging_outputs"]
NESTED = ["tools", "native_tools", "protocols", "executable_smoke", "executable_launcher"]
MANAGED = {name: "Graph" + name.title().replace("_", "") for name in DIRECT if name not in ("runfiles", "sandbox_inputs", "output_ownership")}


def check(directory, name, command):
    path = directory / (name + ".log")
    with path.open("w") as log:
        result = subprocess.run(command, cwd=ROOT, env=bazel_environment(), stdout=log, stderr=subprocess.STDOUT)
    if result.returncode:
        raise SystemExit(f"{name} failed: {path}")
    print(f"PASS {name}", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    args = parser.parse_args()
    args.directory.mkdir(parents=True, exist_ok=False)
    # Windows keeps the standalone SDK controls until the dev suite is qualified there.
    if sys.platform in ("linux", "darwin"):
        targets = ["//tests/suites:graph_" + name for name in DIRECT]
        check(args.directory, "graph", bazel_startup("test", *targets, "--jobs=2", "--local_test_jobs=1",
                                                    "--test_output=all"))
        standalone = NESTED
    else:
        standalone = DIRECT + NESTED
    for name in standalone:
        if name in MANAGED:
            sdk = Path(os.environ['RULES_MSBUILD_DOTNET_ROOT'])
            check(args.directory, name, [str(sdk / 'dotnet.exe'), str(ROOT / 'tests/managed/bin/Release/net11.0/ManagedTests.dll'),
                                         '-parallelMode', 'none', '-class', MANAGED[name]])
        else:
            check(args.directory, name, [sys.executable, str(ROOT / "tests/graph_build" / (name + ".py"))])
    # The integration wrapper opens its runner and workspace through physical runfiles.
    command = bazel_startup("--windows_enable_symlinks", "test", "--enable_runfiles") if os.name == "nt" else bazel_startup("test")
    check(args.directory, "quickstart", [*command, "//tests/integration:quickstart", "//tests/integration:package_sdks", "--test_output=errors"])


if __name__ == "__main__":
    main()
