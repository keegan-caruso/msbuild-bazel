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
cleanup() {
    trap '' INT TERM
    # Include workers started just before an interrupt, even before saving $!.
    local pid
    for pid in $(jobs -p); do
        kill -TERM -- "-$pid" 2>/dev/null || true
    done
    wait || true
    rm -rf -- "$scratch"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

# Give each worker its own process group, including its dotnet children.
set -m
status=0
for ((start = 0; start < ${#projects[@]}; start += 2)); do
    pids=()
    for ((i = start; i < start + 2 && i < ${#projects[@]}; ++i)); do
        project="${projects[$i]}"
        (
            set +m
            # Bash defers the trap until the foreground dotnet process exits.
            trap 'exit 143' TERM
            bash scripts/dotnet.sh build "$project" --configuration Release --no-incremental -warnaserror -m:1
            bash scripts/dotnet.sh format "$project" --verify-no-changes --no-restore --severity warn
        ) </dev/null >"$scratch/$i.log" 2>&1 &
        pids+=("$!")
    done
    for i in "${!pids[@]}"; do
        wait "${pids[$i]}" || status=1
        printf '=== %s ===\n' "${projects[start + i]}"
        cat "$scratch/$((start + i)).log"
    done
done
set +m
if [[ "$status" != 0 ]]; then
    exit "$status"
fi

bash scripts/bazel.sh test //tests/suites:unit_tests //tests/suites:host_tooling_tests \
    //tests/suites:portable_tooling --jobs=2 --local_test_jobs=1 --test_output=errors
