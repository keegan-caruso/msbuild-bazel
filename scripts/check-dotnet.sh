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
scratch="$(mktemp -d "${TMPDIR:-/tmp}/check-dotnet.XXXXXX")"
trap 'rm -rf -- "$scratch"' EXIT
pids=()
logs=()
for i in "${!projects[@]}"; do
    project="${projects[$i]}"
    log="$scratch/$i.log"
    logs+=("$log")
    (
        bash scripts/dotnet.sh build "$project" --configuration Release --no-incremental -warnaserror
        bash scripts/dotnet.sh format "$project" --verify-no-changes --no-restore --severity warn
    ) >"$log" 2>&1 &
    pids+=("$!")
done
status=0
for i in "${!projects[@]}"; do
    if ! wait "${pids[$i]}"; then
        status=1
    fi
    cat "${logs[$i]}"
done
if [[ "$status" != 0 ]]; then
    exit "$status"
fi

bash scripts/bazel.sh test //tests/suites:unit_tests //tests/suites:host_tooling_tests \
    //tests/suites:portable_tooling --jobs=2 --local_test_jobs=1 --test_output=errors
