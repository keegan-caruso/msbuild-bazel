"""Run the small graph acceptance slices, keeping logs outside the repository."""
import argparse
import os
from pathlib import Path
import subprocess
import sys

from fixture_host import bazel_environment, bazel_startup

ROOT = Path(__file__).resolve().parents[2]
SLICES = ["qualify", "sandbox_inputs", "runfiles", "design_time", "replay", "reviewed_dependencies", "source_groups", "output_ownership", "payload_concurrency", "shared_payloads", "publication_queue", "remote_streaming", "remote", "remote_publication", "signing", "package_sdks", "private_assets", "packaging_outputs", "tools", "native_tools", "protocols", "direct_executable_smoke", "executable_launcher"]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    args = parser.parse_args()
    args.directory.mkdir(parents=True, exist_ok=False)
    # These controls compare cold/warm local caches. Ambient HTTP project
    # recovery can turn their fresh-cache correctness controls into hits.
    local_env = bazel_environment()
    for key in ("RULES_MSBUILD_PROJECT_CACHE_URL", "RULES_MSBUILD_PROJECT_CACHE_BEARER_TOKEN", "RULES_MSBUILD_PROJECT_CACHE_READ_ONLY"):
        local_env.pop(key, None)
    for name in SLICES:
        with (args.directory / (name + ".log")).open("w") as log:
            result = subprocess.run([sys.executable, str(ROOT / "tests/graph_build" / (name + ".py"))], cwd=ROOT, env=local_env, stdout=log, stderr=subprocess.STDOUT)
        if result.returncode:
            raise SystemExit(f"{name} failed: {args.directory / (name + '.log')}")
        print(f"PASS {name}", flush=True)
    with (args.directory / "quickstart.log").open("w") as log:
        # The upstream integration wrapper opens its runner and workspace by
        # relative path in a physical runfiles tree.
        command = bazel_startup("--windows_enable_symlinks", "test", "--enable_runfiles") if os.name == "nt" else bazel_startup("test")
        result = subprocess.run([*command, "//tests/integration:quickstart", "--test_output=errors"], cwd=ROOT, env=local_env, stdout=log, stderr=subprocess.STDOUT)
    if result.returncode:
        raise SystemExit(f"quickstart failed; see {args.directory}")
    print("PASS native Bazel integration quickstart", flush=True)


if __name__ == "__main__":
    main()
