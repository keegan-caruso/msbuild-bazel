#!/bin/sh
set -eu
pidfile=/tmp/rules-msbuild-source-runtime-relay.pid
ready=/tmp/rules-msbuild-source-runtime-relay.ready
if [ -f "$pidfile" ]; then
    pid=$(cat "$pidfile")
    case "$pid" in ''|*[!0-9]*) exit 1;; esac
    if [ -r "/proc/$pid/cmdline" ] && tr '\0' '\n' < "/proc/$pid/cmdline" | grep -Fxq /source-runtime/rules/scripts/shared-cache-guest-relay.py; then
        [ -f "$ready" ] && exit 0
        kill "$pid" 2>/dev/null || :
    fi
fi
rm -f "$ready" "$pidfile"
nohup python3 /source-runtime/rules/scripts/shared-cache-guest-relay.py --url "$1" --socket /var/host-services/shared-cache.sock --ready "$ready" >/tmp/rules-msbuild-source-runtime-relay.log 2>&1 </dev/null &
pid=$!
echo "$pid" > "$pidfile"
for attempt in $(seq 1 100); do
    kill -0 "$pid" 2>/dev/null || { cat /tmp/rules-msbuild-source-runtime-relay.log >&2; rm -f "$ready" "$pidfile"; exit 1; }
    [ -f "$ready" ] && exit 0
    sleep 0.1
done
kill "$pid" 2>/dev/null || :
rm -f "$ready" "$pidfile"
echo 'Shared cache relay startup timed out' >&2; exit 1
