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
root=$(mktemp -d)
links=$root/links
mkdir "$links"
pids=()
trap cas_cleanup EXIT
jq --arg root "$root/server" '
    (.stores[].filesystem | .content_path, .temp_path) |= sub("/var/lib/nativelink-server"; $root)
' "$dir/server.json" > "$root/server.json"
cas_start server 127.0.0.1:50051
for port in 50051 50061; do
    (trap '' PIPE; exec systemd-socket-activate -l "$links/$port" "$proxy" "127.0.0.1:$port") &
    pids+=("$!")
done
for ((i=0; i<100; i++)); do
    if [[ -S $links/50051 && -S $links/50061 ]]; then break; fi
    sleep 0.1
done
[[ -S $links/50051 && -S $links/50061 ]]
echo 'test content' > "$root/input"
cas_write 127.0.0.1:50051 "$root/input"

docker() {
    if [[ $1 == image ]]; then echo arm64; return; fi
    [[ $1 == run && $* == *--network=none* && $* == *"$links:/links:ro"* && $* != *"$root/store"* ]] || return 1
    for arg in "$@"; do
        if [[ $arg == *:/worker.json:ro ]]; then
            cp "${arg%:/worker.json:ro}" "$root/worker-$SDK_HOST_CAS.json"
            return
        fi
    done
    return 1
}
export -f docker
export root links
worker() {
    SDK_HOST_CAS=$1 bash "$dir/sdk-worker.sh" fixture "$binary" "$links" /bin/true
}
# An unavailable host cache fails closed without affecting direct workers.
worker 0
if worker 1; then echo 'Worker started without cache' >&2; exit 1; fi

# A competing path and a failed NativeLink start must leave no owned socket.
ln -s "$root/absent" "$links/50052"
if "$dir/host-cas.sh" "$binary" "$links" "$root/store"; then exit 1; fi
[[ $(readlink "$links/50052") == "$root/absent" ]]
unlink "$links/50052"
if "$dir/host-cas.sh" /bin/false "$links" "$root/store"; then exit 1; fi
[[ ! -e $links/50052 && ! -L $links/50052 ]]

start() {
    local limit=${1:-34359738368}
    : > "$root/service.log"
    "$dir/host-cas.sh" "$binary" "$links" "$root/store" "$@" > "$root/service.log" &
    cas_worker=$!
    for ((i=0; i<300; i++)); do
        kill -0 "$cas_worker"
        if grep -q 'Host CAS ready' "$root/service.log"; then break; fi
        sleep 0.1
    done
    grep 'Host CAS ready' "$root/service.log"
    if "$dir/host-cas.sh" "$binary" "$links" "$root/store"; then exit 1; fi
    jq -e --argjson limit "$limit" 'any(.. | objects; .eviction_policy.max_bytes == $limit)' "$root/store"/host-cas.*
    cas_read "unix://$links/50052" "$root/input" > "$root/output"
    cmp "$root/input" "$root/output"
}

stop() {
    kill "$cas_worker"
    wait "$cas_worker"
    unset cas_worker
    cmp "$root/input" "$(cas_blob store input)"
}

start
worker 1
worker 0
jq -e '.stores[1].fast_slow.slow.grpc.endpoints[0].address == "grpc://127.0.0.1:50051"' "$root/worker-0.json"
jq -e 'any(.. | strings; . == "grpc://127.0.0.1:50052")' "$root/worker-1.json"
diff <(jq 'del(.stores[1].fast_slow.slow)' "$root/worker-0.json") \
     <(jq 'del(.stores[1].fast_slow.slow)' "$root/worker-1.json")
stop
[[ ! -e $links/50052 ]]

# Force the restart to use persisted content after central loses it.
mv "$(cas_blob server input)" "$root/held"
start 10485760
# Leave an unrelated socket at the published path before shutdown.
unlink "$links/50052"
ln "$links/50051" "$links/50052"
stop
[[ $links/50052 -ef $links/50051 ]]
