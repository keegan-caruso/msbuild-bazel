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
stage=
children=()
# shellcheck disable=SC2329 # Invoked by the EXIT trap.
cleanup() {
    trap - EXIT TERM INT
    for pid in "${children[@]}"; do kill "$pid" 2>/dev/null || true; done
    wait
    rm -f "$config"
    if [[ -d $stage ]]; then
        if [[ ! -L $socket && $socket -ef $stage/cas ]]; then unlink "$socket"; fi
        rm -f "$stage/cas"
        rmdir "$stage"
    fi
}
trap 'cleanup' EXIT
trap 'exit 0' TERM INT
jq -n --arg root "$root" --argjson max_bytes "$max_bytes" --argjson zstd "$zstd" \
    --arg upstream grpc://127.0.0.1:50053 --arg listen 127.0.0.1:50052 \
    -f "$dir/host-cas.jq" > "$config"

# Match systemd's default for services. Keep proxyd alive if a client
# disconnects while a response is being spliced into its socket.
bridge() {
    trap '' PIPE
    exec systemd-socket-activate -l "$1" "$proxy" "$2"
}

bridge 127.0.0.1:50053 "$links/50051" &
children+=("$!")
"$binary" "$config" &
children+=("$!")
stage=$(mktemp -d "$links/.cas.XXXXXX")
bridge "$stage/cas" 127.0.0.1:50052 &
children+=("$!")

# GET / exercises both bridges without running store health checks.
deadline=$((SECONDS + 30))
while (( SECONDS < deadline )); do
    for pid in "${children[@]}"; do
        if ! kill -0 "$pid" 2>/dev/null; then
            echo 'Host CAS child failed to start' >&2
            exit 1
        fi
    done
    if curl --noproxy '*' -s --max-time 1 -o /dev/null http://127.0.0.1:50053/ &&
       curl --noproxy '*' -s --max-time 1 -o /dev/null --unix-socket "$stage/cas" http://localhost/; then
        # Publish atomically without replacing a competing service's socket.
        ln -T "$stage/cas" "$socket"
        echo "Host CAS ready at $socket"
        status=0
        wait -n || status=$?
        echo "Host CAS child exited unexpectedly with status $status" >&2
        exit 1
    fi
    sleep 0.1
done
echo 'Host CAS readiness timed out' >&2
exit 1
