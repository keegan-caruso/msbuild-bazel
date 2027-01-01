#!/usr/bin/env bash
# Run one action per container. A supervisor can invoke this again on exit.
set -euo pipefail
dir=$(cd "$(dirname "$0")" && pwd)
image=${1:?Expected a Debian source-build image}
binary=${2:?Expected an absolute path to NativeLink 1.9.0}
links=${3:?Expected a directory of forwarded Unix sockets}
helper=${4:?Expected an absolute path to the static Linux rbe-helper for the image architecture}
[[ $helper == /* && -x $helper ]]
[[ -x $binary && -S $links/50051 && -S $links/50061 ]]
set --
cas=50051
case ${SDK_HOST_CAS:-0} in
    0) ;;
    1)
        set -- --host-cas
        cas=50052
        curl --noproxy '*' -sS --max-time 2 -o /dev/null --unix-socket "$links/$cas" http://localhost/
        ;;
    *) echo 'SDK_HOST_CAS must be 0 or 1' >&2; exit 1 ;;
esac
lock=$(cat "$dir/../../../containers/debian-trixie.sha256")
[[ $lock =~ ^[0-9a-f]{64}$ ]]
id=$(docker image inspect --format '{{.Id}}' "$image")
arch=$(docker image inspect --format '{{.Architecture}}' "$id")
[[ $arch == arm64 || $arch == amd64 ]]

# Keep all writes, including the fast CAS and /tmp, in the disposable layer.
# Reuse only the service endpoints and store wiring from the smoke worker.
config=$(mktemp)
trap 'rm -f "$config"' EXIT
jq --arg lock "$lock" --arg arch "$arch" --arg name "sdk-$(hostname)" '
    .stores[1].fast_slow.fast.filesystem |= (
        .content_path = "/tmp/nativelink/cas" |
        .temp_path = "/tmp/nativelink/tmp" |
        .eviction_policy.max_bytes = 34359738368
    ) |
    .workers[0].local |= (
        .name = $name |
        .work_directory = "/tmp/nativelink/work" |
        .single_use = true |
        .max_action_timeout_s = 7200 |
        .platform_properties["rules-msbuild-worker"].values = ["source_build_worker_v2"] |
        .platform_properties["rules-msbuild-arch"].values = [$arch] |
        .platform_properties["rules-msbuild-lock"].values = [$lock]
    )' "$dir/smoke.json" |
    if [[ $cas == 50052 ]]; then
        jq --arg endpoint "grpc://127.0.0.1:$cas" -f "$dir/worker-cas.jq"
    else
        cat
    fi > "$config"
chmod 644 "$config"
docker run --name rules-msbuild-sdk --rm --init --user=1000:1000 --network=none --cap-drop=ALL --security-opt=no-new-privileges \
    -v "$links:/links:ro" -v "$binary:/nativelink:ro" -v "$config:/worker.json:ro" \
    -v "$helper:/rbe-helper:ro" "$id" /bin/bash -ec '
        echo "$1  /etc/rules-msbuild-toolchain.json" | sha256sum -c -
        shift
        /rbe-helper proxy /links "$@" &
        proxy=$!
        if ! /rbe-helper ready "$@"; then
            kill "$proxy" 2>/dev/null || true
            exit 1
        fi
        kill -0 "$proxy"
        exec /nativelink /worker.json
    ' worker "$lock" "$@"
