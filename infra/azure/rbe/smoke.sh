#!/usr/bin/env bash
set -euo pipefail

bazelisk=${RULES_MSBUILD_BAZELISK:-bazelisk}
dir=$(cd "$(dirname "$0")" && pwd)
export USE_BAZEL_VERSION
USE_BAZEL_VERSION=$(cat "$dir/../../../.bazelversion")
fixture=$(mktemp -d)
lease=

stop_worker() {
    if [[ -n $lease ]]; then
        "$dir/tailscale.sh" smoke-stop "$lease"
        lease=
    fi
}

trap 'cd "$dir"; rm -rf "$fixture"; stop_worker' EXIT
if [[ ${1-} == --azure ]]; then
    shift
    if ! result=$("$dir/tailscale.sh" smoke-start "$@"); then
        echo "$result" >&2
        exit 1
    fi
    lease=$(sed -n 's/^RBE_LEASE=//p' <<<"$result")
    host=$(sed -n 's/^RBE_HOST=//p' <<<"$result")
    [[ $lease =~ ^[0-9a-f]{32}$ && $host =~ ^[0-9.]+$ ]] || {
        echo "Missing worker timer or Tailscale IP: $result" >&2
        exit 1
    }
    endpoint=grpc://$host:50051
else
    endpoint=grpc://${RBE_HOST:-127.0.0.1}:${1:-50051}
fi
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
stop_worker
build recover --experimental_remote_require_cached
jq -es 'any(.[]; .mnemonic == "Genrule" and .cacheHit == true)' recover.json >/dev/null
echo "Verified Linux ARM64 remote execution and cache-only recovery."
