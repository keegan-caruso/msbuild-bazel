#!/bin/sh
set -eu
url=$1
shift
rules=/source-runtime/rules
if [ "${1:-}" = --rules ]; then rules=$2; shift 2; fi
socket=/var/host-services/shared-cache.sock
pidfile=/tmp/rules-msbuild-source-runtime-relay.pid
ready=/tmp/rules-msbuild-source-runtime-relay.ready
log=/tmp/rules-msbuild-source-runtime-relay.log
stop_relay() {
    # The managed launcher can still be acquiring/building its SDK on timeout.
    # Stop its own children too, without touching a separate Bazel server.
    if [ -r "/proc/$1/task/$1/children" ]; then
        for child in $(cat "/proc/$1/task/$1/children"); do stop_relay "$child"; done
    fi
    kill "$1" 2>/dev/null || :
}
for tool in bash bazelisk nohup; do
    command -v "$tool" >/dev/null || { echo "Shared cache relay requires $tool in the guest" >&2; exit 1; }
done
[ -S "$socket" ] || { echo 'Shared cache relay requires the mounted host UNIX socket' >&2; exit 1; }
if [ -f "$pidfile" ]; then
    pid=$(cat "$pidfile")
    case "$pid" in ''|*[!0-9]*) echo 'Invalid shared cache relay PID file' >&2; exit 1;; esac
    arguments=
    if [ -r "/proc/$pid/cmdline" ]; then arguments=$(tr '\0' '\n' < "/proc/$pid/cmdline"); fi
    if printf '%s\n' "$arguments" | grep -Fxq guest && printf '%s\n' "$arguments" | grep -Fxq "$ready" &&
        { printf '%s\n' "$arguments" | grep -Fxq "$rules/scripts/managed.sh" || printf '%s\n' "$arguments" | grep -Fxq "$rules/.cache/managed/tests/graph_build/Cache/app/Cache.dll"; }; then
        [ -f "$ready" ] && exit 0
        stop_relay "$pid"
    fi
fi
rm -f "$ready" "$pidfile"
nohup bash "$rules/scripts/managed.sh" tests/graph_build/Cache/Cache.csproj guest \
    --url "$url" "$@" --socket "$socket" --ready "$ready" >"$log" 2>&1 </dev/null &
pid=$!
echo "$pid" > "$pidfile"
# A fresh guest can download Bazel and the pinned SDK before the relay starts.
seconds=${RULES_MSBUILD_RELAY_STARTUP_SECONDS:-900}
case "$seconds" in ''|*[!0-9]*|0) echo 'Expected a positive relay startup timeout' >&2; stop_relay "$pid"; wait "$pid" 2>/dev/null || :; rm -f "$pidfile"; exit 1;; esac
attempt=0
while [ "$attempt" -lt "$((seconds * 10))" ]; do
    kill -0 "$pid" 2>/dev/null || { cat "$log" >&2; rm -f "$ready" "$pidfile"; exit 1; }
    [ -f "$ready" ] && exit 0
    sleep 0.1
    attempt=$((attempt + 1))
done
stop_relay "$pid"
wait "$pid" 2>/dev/null || :
rm -f "$ready" "$pidfile"
echo 'Shared cache relay startup timed out' >&2; exit 1
