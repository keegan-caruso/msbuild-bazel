#!/usr/bin/env bash
test "$*" = "info --announce_rc output_base" || exit 1
echo "build --disk_cache=/private/path --remote_cache=https://secret.invalid" >&2
echo "$TEST_TMPDIR"
