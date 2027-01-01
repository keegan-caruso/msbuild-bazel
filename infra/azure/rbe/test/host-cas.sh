#!/usr/bin/env bash
# Run on an idle Linux host with NativeLink 1.9.0. Docker is stubbed.
set -euo pipefail
dir=$(cd "$(dirname "$0")/.." && pwd)
# shellcheck source=infra/azure/rbe/test/cas.sh
source "$dir/test/cas.sh"
for port in 50051 50052 50053 50061; do
    if (: > "/dev/tcp/127.0.0.1/$port") 2>/dev/null; then
        echo "Test port $port already in use" >&2
        exit 1
    fi
done
binary=${1:?Expected an absolute NativeLink path}
proxy=/usr/lib/systemd/systemd-socket-proxyd
tmp=$(mktemp -d)
links=$tmp/links
mkdir "$links"
trap 'kill $(jobs -pr) 2>/dev/null || true; wait; rm -rf "$tmp"' EXIT
jq --arg root "$tmp/server" '
    (.stores[].filesystem | .content_path, .temp_path) |= sub("/var/lib/nativelink-server"; $root)
' "$dir/server.json" > "$tmp/server.json"
"$binary" "$tmp/server.json" &
central=$!
for port in 50051 50061; do
    systemd-socket-activate -l "$links/$port" "$proxy" "127.0.0.1:$port" &
done
for ((i=0; i<100; i++)); do
    if [[ -S $links/50051 && -S $links/50061 ]] &&
        curl --noproxy '*' -s --max-time 1 -o /dev/null --unix-socket "$links/50051" http://localhost/; then break; fi
    sleep 0.1
done
kill -0 "$central"
echo 'test content' > "$tmp/input"
cas_write 127.0.0.1:50051 "$tmp/input"

docker() {
    if [[ $1 == image ]]; then echo arm64; return; fi
    [[ $1 == run && $* == *--network=none* && $* != *"$tmp/store"* ]]
    for arg in "$@"; do
        if [[ $arg == *:/worker.json:ro ]]; then
            cp "${arg%:/worker.json:ro}" "$tmp/worker-$SDK_HOST_CAS.json"
            return
        fi
    done
    return 1
}
export -f docker
export tmp
worker() {
    SDK_HOST_CAS=$1 bash "$dir/sdk-worker.sh" fixture "$binary" "$links" /bin/true
}
worker 0
if worker 1; then echo 'Worker started without cache' >&2; exit 1; fi

for limit in 34359738368 10485760; do
    "$dir/host-cas.sh" "$binary" "$links" "$tmp/store" "$limit" > "$tmp/service.log" &
    service=$!
    for ((i=0; i<300; i++)); do
        kill -0 "$service"
        if grep -q 'Host CAS ready' "$tmp/service.log"; then break; fi
        sleep 0.1
    done
    grep 'Host CAS ready' "$tmp/service.log"
    if "$dir/host-cas.sh" "$binary" "$links" "$tmp/store"; then exit 1; fi
    jq -e --argjson limit "$limit" 'any(.. | objects; .eviction_policy.max_bytes == $limit)' "$tmp/store"/host-cas.*
    cas_read 127.0.0.1:50052 "$tmp/input" > "$tmp/output"
    cmp "$tmp/input" "$tmp/output"
    worker 1
    worker 0
    jq -e '.stores[1].fast_slow.slow.grpc.endpoints[0].address == "grpc://127.0.0.1:50051"' "$tmp/worker-0.json"
    jq -e 'any(.. | strings; . == "grpc://127.0.0.1:50052")' "$tmp/worker-1.json"
    diff <(jq 'del(.stores[1].fast_slow.slow)' "$tmp/worker-0.json") \
         <(jq 'del(.stores[1].fast_slow.slow)' "$tmp/worker-1.json")
    kill "$service"
    wait "$service"
    [[ ! -e $links/50052 && -d $tmp/store/cas ]]
done
