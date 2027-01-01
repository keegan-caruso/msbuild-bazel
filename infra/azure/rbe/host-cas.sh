#!/usr/bin/env bash
# Run under a supervisor independently of the single-action containers.
set -euo pipefail
umask 077
dir=$(cd "$(dirname "$0")" && pwd)
binary=${1:?Expected an absolute path to NativeLink 1.9.0}
links=$(realpath "${2:?Expected the worker socket directory}")
root=$(realpath -m "${3:?Expected a dedicated cache directory}")
max_bytes=${4:-34359738368}
zstd=${SDK_HOST_CAS_ZSTD:-false}
proxy=/usr/lib/systemd/systemd-socket-proxyd

[[ $binary == /* && -x $binary && -x $proxy && -S $links/50051 ]]
[[ $max_bytes =~ ^[1-9][0-9]*$ && $zstd =~ ^(true|false)$ ]]
# Only the sockets are mounted into workers. Keep the host store outside.
[[ $root/ != "$links/"* && $links/ != "$root/"* && $root != / && $links != / ]]
mkdir -p "$root"
exec 9< "$root" 8< "$links"
if ! flock -n 9 || ! flock -n 8; then
    echo 'Host CAS already running' >&2
    exit 1
fi
socket=$links/50052
if [[ -e $socket || -L $socket ]]; then
    echo "Refusing to replace $socket" >&2
    exit 1
fi

config=$(mktemp "$root/host-cas.XXXXXXXX")
children=()
# shellcheck disable=SC2329 # Invoked by the EXIT trap.
cleanup() {
    trap - EXIT TERM INT
    for pid in "${children[@]}"; do kill "$pid" 2>/dev/null || true; done
    wait
    rm -f "$config"
    if [[ -S $socket ]]; then unlink "$socket"; fi
}
trap 'cleanup' EXIT
trap 'exit 0' TERM INT
jq -n --arg root "$root" --argjson max_bytes "$max_bytes" --argjson zstd "$zstd" \
    --arg upstream grpc://127.0.0.1:50053 --arg listen 127.0.0.1:50052 \
    -f "$dir/host-cas.jq" > "$config"

# The host can reach central storage only through its forwarded socket.
systemd-socket-activate -l 127.0.0.1:50053 "$proxy" "$links/50051" &
children+=("$!")
"$binary" "$config" &
children+=("$!")
systemd-socket-activate -l "$socket" "$proxy" 127.0.0.1:50052 &
children+=("$!")

# GET / exercises both bridges without triggering storage writes from /status.
deadline=$((SECONDS + 30))
while (( SECONDS < deadline )); do
    for pid in "${children[@]}"; do kill -0 "$pid"; done
    if curl --noproxy '*' -s --max-time 1 -o /dev/null http://127.0.0.1:50053/ &&
       curl --noproxy '*' -s --max-time 1 -o /dev/null --unix-socket "$socket" http://localhost/; then
        echo "Host CAS ready at $socket"
        wait -n
        echo 'Host CAS child exited unexpectedly' >&2
        exit 1
    fi
    sleep 0.1
done
echo 'Host CAS readiness timed out' >&2
exit 1
