#!/usr/bin/env bash
set -euo pipefail

bazelisk=${RULES_MSBUILD_BAZELISK:-bazelisk}
export USE_BAZEL_VERSION
USE_BAZEL_VERSION=$(cat "$(dirname "$0")/../../../.bazelversion")
endpoint=grpc://127.0.0.1:${1:-50051}
fixture=$(mktemp -d)
trap 'rm -rf "$fixture"' EXIT
cd "$fixture"
touch MODULE.bazel
cat > BUILD.bazel <<'BUILD'
genrule(
    name = "probe",
    srcs = ["nonce"],
    outs = ["result"],
    cmd = "(uname -sm && cat $(location nonce)) > $@",
    exec_properties = {
        "OSFamily": "linux",
        "cpu_count": "1",
        "rules-msbuild-worker": "smoke",
    },
)
BUILD
basename "$fixture" > nonce
printf 'Linux aarch64\n' > expected
cat nonce >> expected

build() {
    local phase=$1
    shift
    "$bazelisk" --ignore_all_rc_files --batch --output_base="$fixture/$phase" build //:probe \
        --remote_cache="$endpoint" --disk_cache= --remote_download_outputs=all \
        --noremote_local_fallback --noremote_upload_local_results \
        --execution_log_json_file="$fixture/$phase.json" "$@"
    cmp expected bazel-bin/result
}

build execute --remote_executor="$endpoint" --spawn_strategy=remote --noremote_accept_cached
jq -es 'any(.[]; .mnemonic == "Genrule" and .runner == "remote" and (.cacheHit | not))' execute.json >/dev/null
build recover --experimental_remote_require_cached
jq -es 'any(.[]; .mnemonic == "Genrule" and .cacheHit == true)' recover.json >/dev/null
echo "Verified Linux ARM64 remote execution and cache-only recovery."
