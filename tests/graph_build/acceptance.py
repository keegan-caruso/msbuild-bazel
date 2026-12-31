"""Run the small graph acceptance slices, keeping logs outside the repository."""
import argparse
import os
from pathlib import Path
import subprocess

from fixture_host import bazel_environment, bazel_startup

ROOT = Path(__file__).resolve().parents[2]
DIRECT = ["qualify", "sandbox_inputs", "runfiles", "design_time", "reviewed_dependencies",
          "source_groups", "output_ownership", "signing", "private_assets", "packaging_outputs"]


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
    if os.name != 'nt':
        check(args.directory, "graph", bazel_startup("test", "//tests/suites:acceptance", "--jobs=2", "--local_test_jobs=1",
                                                    "--test_output=all"))
        return

    # Windows runs the same classes and probes from standalone Release assemblies.
    dotnet = Path(os.environ['RULES_MSBUILD_DOTNET_ROOT']) / 'dotnet.exe'
    assembly = ROOT / 'tests/managed/bin/Release/net11.0/ManagedTests.dll'
    for name in DIRECT:
        case = 'Graph' + name.title().replace('_', '')
        report = args.directory.resolve() / (name + '.xml')
        check(args.directory, name, [dotnet, assembly, '-parallelMode', 'none', '-class', case, '-result-junit', report])
        if '<testcase ' not in report.read_text(encoding='utf-8'):
            raise SystemExit(f'{case} selected no tests: {report}')
    integration = ROOT / 'tests/integration'
    check(args.directory, "build", [dotnet, "build", integration / "Integration.csproj", "-c", "Release"])
    for name in ("tools", "native_tools", "protocols", "executable_smoke", "executable_launcher"):
        check(args.directory, name, [dotnet, integration / "bin/Release/net11.0/Integration.dll",
                                     "standalone", "graph_" + name, *bazel_startup()])
    check(args.directory, "integration", bazel_startup("--windows_enable_symlinks", "test", "--enable_runfiles",
                                                       "//tests/integration:source_globs", "//tests/integration:package_sdks",
                                                       "--test_output=errors"))


if __name__ == "__main__":
    main()
