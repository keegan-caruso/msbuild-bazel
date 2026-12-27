#!/bin/sh
set -eu
stamp=/source-runtime/rules/.rules.sha256
if [ -f "$stamp" ] && [ "$(cat "$stamp")" = "$1" ]; then
    exit 0
fi
mkdir -p /source-runtime/rules
tar -xf /host/rules.tar -C /source-runtime/rules
printf '%s\n' "$1" > "$stamp"
