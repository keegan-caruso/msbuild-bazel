#!/usr/bin/env bash
# Standalone managed tests. Build the tools in Release first.
set -euo pipefail
exec bash "$(dirname -- "${BASH_SOURCE[0]}")/managed.sh" tests/managed/ManagedTests.csproj -parallelMode none "$@"
