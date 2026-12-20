#!/usr/bin/env bash
exec "$BIT_BAZEL_BINARY" --ignore_all_rc_files --output_base="$SDK_UPDATE_OUTPUT_BASE" "$@"
