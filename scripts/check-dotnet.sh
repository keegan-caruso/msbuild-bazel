#!/usr/bin/env bash
# Build only repository-owned tooling and unit tests; fixture builds retain their own policy.
set -euo pipefail
repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"
source "$repo_root/scripts/env.sh"
case "${1:-}" in
    '') projects=(tools/Tooling/Tooling.csproj tools/ArtifactTools/ArtifactTools.csproj tools/ProjectSync/ProjectSync.csproj tools/GraphBuild/GraphBuild.csproj) ;;
    *) echo 'Usage: check-dotnet.sh' >&2; exit 2 ;;
esac
for project in "${projects[@]}"; do
    bash scripts/dotnet.sh build "$project" --configuration Release --no-incremental -warnaserror
    bash scripts/dotnet.sh format "$project" --verify-no-changes --no-restore \
        --severity warn
done

# The dev SDK extension currently selects Linux and macOS archives.
case "$(uname -s)" in
    Linux|Darwin)
        "${RULES_MSBUILD_PYTHON:-python3}" -m unittest discover -s tests/host_tooling -p test_checks.py -v
        bash scripts/bazel.sh test //tests/suites:unit_tests //tests/suites:code_style_tests \
            //tests/suites:host_tooling_tests //tests/suites:portable_tooling --jobs=2 --local_test_jobs=1 --test_output=errors ;;
    *)
        for suite in code_style host_tooling tooling artifact_tools project_sync; do
            "${RULES_MSBUILD_PYTHON:-python3}" -m unittest discover -s "tests/$suite" -v
        done ;;
esac
