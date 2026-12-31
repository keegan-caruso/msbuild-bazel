#!/usr/bin/env bash
# Run graph acceptance and keep each step's output in a new directory.
set -euo pipefail
if [[ ${1:-} == -h || ${1:-} == --help ]]; then
    echo "Usage: $0 NEW_DIR"
    echo "Run graph acceptance and save logs in a new directory."
    exit 0
fi
if [[ $# != 1 || -z ${1:-} || $1 == -* ]]; then
    echo "Usage: $0 NEW_DIR" >&2
    exit 2
fi
mkdir -p -- "$(dirname -- "$1")"
mkdir -- "$1"
results="$(cd -- "$1" && pwd -P)"
cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.."

check() {
    local log="$results/$1.log" name="$1"
    shift
    if ! "$@" >"$log" 2>&1; then
        echo "$name failed: $log" >&2
        exit 1
    fi
    echo "PASS $name"
}

USE_BAZEL_VERSION="${USE_BAZEL_VERSION:-$(tr -d '\r\n' < .bazelversion)}"
export USE_BAZEL_VERSION
launcher="${RULES_MSBUILD_BAZEL:-${RULES_MSBUILD_BAZELISK:-}}"
bazel=("${launcher:-bazelisk}")
if [[ ${OS:-} == Windows_NT ]]; then
    # Preserve Bazel labels when Git Bash launches a native executable.
    export MSYS2_ARG_CONV_EXCL="//${MSYS2_ARG_CONV_EXCL:+;$MSYS2_ARG_CONV_EXCL}"
    if [[ ${bazel[0]} == *.[sS][hH] ]]; then
        bazel=("${RULES_MSBUILD_BASH:?Set RULES_MSBUILD_BASH for a shell launcher}" "${bazel[@]}")
    elif [[ -z $launcher ]]; then
        bazel=(bazelisk.exe)
    fi
fi
case "${RULES_MSBUILD_BAZEL_MODE:-server}" in
    batch) bazel+=(--batch) ;;
    server) ;;
    *) echo "RULES_MSBUILD_BAZEL_MODE must be batch or server" >&2; exit 2 ;;
esac

if [[ ${OS:-} != Windows_NT ]]; then
    check graph "${bazel[@]}" test //tests/suites:acceptance --jobs=2 --local_test_jobs=1 --test_output=all
    exit 0
fi

# Windows runs the same classes and probes from standalone Release assemblies.
dotnet="${RULES_MSBUILD_DOTNET_ROOT:?Set RULES_MSBUILD_DOTNET_ROOT}/dotnet.exe"
for test in qualify:GraphQualify sandbox_inputs:GraphSandboxInputs runfiles:GraphRunfiles \
    design_time:GraphDesignTime reviewed_dependencies:GraphReviewedDependencies \
    source_groups:GraphSourceGroups output_ownership:GraphOutputOwnership signing:GraphSigning \
    private_assets:GraphPrivateAssets packaging_outputs:GraphPackagingOutputs; do
    name="${test%:*}"
    class="${test#*:}"
    report="$results/$name.xml"
    check "$name" "$dotnet" tests/managed/bin/Release/net11.0/ManagedTests.dll \
        -parallelMode none -class "$class" -result-junit "$report"
    grep -q '<testcase ' "$report" || { echo "$class selected no tests: $report" >&2; exit 1; }
done

check build "$dotnet" build tests/integration/Integration.csproj -c Release
for name in tools native_tools protocols executable_smoke executable_launcher; do
    check "$name" "$dotnet" tests/integration/bin/Release/net11.0/Integration.dll \
        standalone "graph_$name" "${bazel[@]}"
done
check integration "${bazel[@]}" --windows_enable_symlinks test --enable_runfiles \
    //tests/integration:source_globs //tests/integration:package_sdks --test_output=errors
