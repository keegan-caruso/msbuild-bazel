#!/usr/bin/env bash
# Shared phases for local checks, the version matrix, and manual Linux CI.
set -euo pipefail

run_validation_phase() {
    local phase="${1:-}" evidence="${2:-}"
    case "$phase" in
        common)
            git diff --check
            case "$(uname -s)" in
                Linux|Darwin)
                    bash scripts/bazel.sh test //tests/suites:benchmarks_tests //tests/suites:ci_tests //tests/suites:bootstrap_tests \
                        //tests/suites:source_sdk_tests --jobs=2 --local_test_jobs=1 --test_output=errors ;;
                *)
                    python3 -m unittest discover -s tests/ci -v
                    python3 -m unittest discover -s tests/bootstrap -v
                    python3 -m unittest discover -s tests/benchmarks -v ;;
            esac
            bash scripts/check-dotnet.sh
            ;;
        version)
            bash scripts/check.sh
            bash scripts/check-analysis.sh
            python3 -m unittest discover -s tests/sdk_repository -v
            ;;
        acceptance)
            if [[ -z "$evidence" ]]; then
                echo 'Acceptance requires a fresh evidence directory.' >&2
                return 2
            fi
            python3 tests/graph_build/acceptance.py "$evidence"
            ;;
        *) echo 'Usage: validation.sh common|version|acceptance [evidence-directory]' >&2; return 2 ;;
    esac
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
    source "$(dirname -- "${BASH_SOURCE[0]}")/env.sh"
    cd "$REPO_ROOT"
    run_validation_phase "$@"
fi
