#!/usr/bin/env bash
# Run one action per container. A supervisor can invoke this again on exit.
set -euo pipefail
dir=$(cd "$(dirname "$0")" && pwd)
image=${1:?Expected a Debian source-build image}
binary=${2:?Expected an absolute path to NativeLink 1.9.0}
links=${3:?Expected a directory of forwarded Unix sockets}
helper=${4:?Expected an absolute path to the static Linux rbe-helper for the image architecture}
worker=${SDK_WORKER_NAME:-sdk-$(hostname)}
container=${SDK_CONTAINER_NAME:-rules-msbuild-sdk}
for path in "$binary" "$links" "$helper" "${TMPDIR:-/tmp}"; do
    if [[ $path != /* || $path == *:* || $path == *$'\n'* ]]; then
        echo 'Docker bind sources must be absolute paths without colons or newlines.' >&2
        exit 1
    fi
done
[[ -f $helper && -x $helper && -f $binary && -x $binary && -S $links/50051 && -S $links/50061 ]]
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
lock=$(cat "$dir/../../../msbuild/source_native/debian-trixie.sha256")
[[ $lock =~ ^[0-9a-f]{64}$ ]]
id=$(docker image inspect --format '{{.Id}}' "$image")
arch=$(docker image inspect --format '{{.Architecture}}' "$id")
# Hash the executable extracted from the NativeLink 1.9.0 Linux musl release for the image.
case $arch in
    arm64) digest=314193eb1da3ea8eb6636a4f6fdf54ea202b3522a32a7ec30b7402b867c28c72 ;;
    amd64) digest=489a10035681c24c5a7f49021605b173687c34bcab1b87c432d8e1d91dd192b3 ;;
    *) echo "Unsupported image architecture: $arch" >&2; exit 1 ;;
esac
if [[ $(sha256sum < "$binary" | cut -d ' ' -f1) != "$digest" ]]; then
    echo "Expected the NativeLink 1.9.0 Linux $arch executable." >&2
    exit 1
fi

# Keep all writes, including the fast CAS and /tmp, in the disposable layer.
# Reuse only the service endpoints and store wiring from the smoke worker.
config=$(mktemp "${TMPDIR:-/tmp}/sdk-worker.XXXXXXXX")
trap 'rm -f "$config"' EXIT
jq --arg lock "$lock" --arg arch "$arch" --arg name "$worker" '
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
docker run --name "$container" --rm --init --user=1000:1000 --network=none --cap-drop=ALL --security-opt=no-new-privileges \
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
