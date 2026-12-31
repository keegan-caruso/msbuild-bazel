#!/usr/bin/env bash
set -euo pipefail
root=$(cd -- "$(dirname -- "$0")/.." && pwd)
exec bash "$root/scripts/managed.sh" scripts/source_runtime/RuntimeSetup.csproj source "$@"
