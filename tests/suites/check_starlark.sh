#!/usr/bin/env bash
set -euo pipefail
buildifier="$1"
shift
files=()
for file in "$@"; do
    case "$(basename "$file")" in
        *.bzl|BUILD|BUILD.bazel|MODULE.bazel|*.MODULE.bazel) files+=("$file") ;;
    esac
done
if [[ ${#files[@]} -eq 0 ]]; then
    echo 'No Starlark files selected for linting' >&2
    exit 1
fi
exec "$buildifier" -mode=check -lint=warn "${files[@]}"
