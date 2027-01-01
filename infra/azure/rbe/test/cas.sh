#!/usr/bin/env bash
# Source from NativeLink probes using set -euo pipefail and grpcurl 1.9.3.
cas_proto_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)

cas_rpc() {
    "${GRPCURL:-grpcurl}" -plaintext -max-time 30 -import-path "$cas_proto_dir" \
        -proto byte-stream.proto -d @ "$1" "google.bytestream.ByteStream/$2"
}

cas_resource() {
    local digest
    if command -v sha256sum >/dev/null; then digest=$(sha256sum < "$1"); else digest=$(shasum -a 256 < "$1"); fi
    printf 'blobs/%s/%s' "${digest%% *}" "$(wc -c < "$1" | tr -d ' ')"
}

# Read using the digest of a known fixture. Each response is independently encoded.
cas_read() {
    printf '{"resourceName":"%s"}\n' "$(cas_resource "$2")" |
        cas_rpc "$1" Read | jq -r '.data // empty' |
        while IFS= read -r chunk; do printf %s "$chunk" | base64 -d; done
}

cas_write() {
    local resource uuid
    if [[ -r /proc/sys/kernel/random/uuid ]]; then
        read -r uuid < /proc/sys/kernel/random/uuid
    else
        uuid=$(uuidgen)
    fi
    resource=uploads/$uuid/$(cas_resource "$2")
    base64 < "$2" | tr -d '\n' | jq -Rs --arg name "$resource" '{resourceName:$name, finishWrite:true, data:.}' |
        cas_rpc "$1" Write | jq -e --arg size "${resource##*/}" '.committedSize == $size' >/dev/null
}

# Keep the real scheduler and both CAS tiers private to this fixture.
cas_cleanup() {
    local pid
    if [[ -n ${cas_worker:-} ]]; then kill "$cas_worker" 2>/dev/null || :; fi
    for pid in "${pids[@]}"; do kill "$pid" 2>/dev/null || :; done
    wait || :
    rm -rf "$root"
}

cas_start() {
    local name=$1 address=$2
    if curl -s --max-time 1 "http://$address/status" >/dev/null; then
        echo "$address already in use" >&2
        exit 1
    fi
    "$binary" "$root/$name.json" >"$root/$name.log" 2>&1 &
    pids+=("$!")
    for _ in {1..100}; do
        kill -0 "$!" 2>/dev/null || break
        if curl -fs --max-time 1 "http://$address/status" >/dev/null; then return; fi
        sleep .1
    done
    tail -30 "$root/$name.log" >&2
    exit 1
}

cas_fixture() {
    binary=${1:?Expected NativeLink binary}
    central=127.0.0.1:58151
    host=127.0.0.1:58152
    scheduler=127.0.0.1:58161
    root=$(mktemp -d)
    pids=()
    trap cas_cleanup EXIT
    jq --arg root "$root/central" --arg central "$central" --arg scheduler "$scheduler" '
        (.stores[].filesystem | .content_path, .temp_path) |= sub("/var/lib/nativelink-server"; $root) |
        .servers[0].listener.http.socket_address = $central |
        .servers[1].listener.http.socket_address = $scheduler |
        .schedulers[0].simple += {max_job_retries: 1, no_worker_action_timeout_s: 5}
    ' "$cas_proto_dir/../server.json" > "$root/central.json"
    jq -n --arg root "$root/host" --arg upstream "grpc://$central" --arg listen "$host" \
        --argjson max_bytes "$2" --argjson zstd false -f "$cas_proto_dir/../host-cas.jq" > "$root/host.json"
    cas_start central "$central"
    cas_start host "$host"
}

# NativeLink's filesystem store names include both the digest and the generation.
cas_blob() {
    local key
    key=$(cas_resource "$root/$2")
    key=${key#blobs/}
    find "$root/$1/cas" -type f -name "${key/\//-}-*"
}
