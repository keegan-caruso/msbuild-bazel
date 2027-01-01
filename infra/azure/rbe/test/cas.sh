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
