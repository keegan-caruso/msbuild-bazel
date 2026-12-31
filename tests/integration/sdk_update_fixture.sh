#!/usr/bin/env bash
exec "$BIT_BAZEL_BINARY" --output_base="$SDK_UPDATE_OUTPUT_BASE" "$@"
