#!/usr/bin/env bash
# SDK-free rule contracts, plus action metadata unavailable to analysis tests.
set -euo pipefail
source "$(dirname -- "${BASH_SOURCE[0]}")/env.sh"
cd "$REPO_ROOT"
bash scripts/bazel.sh test //tests/analysis/... --test_output=errors --lockfile_mode=off
python3 tests/analysis/execution_requirements.py
case "$(uname -s)" in
    Linux|Darwin) bash scripts/bazel.sh test //tests/suites:sdk_contracts_tests --test_output=errors ;;
    *) python3 -m unittest discover -s tests/sdk_contracts -v ;;
esac
