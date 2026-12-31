#!/usr/bin/env bash
# Keep Bazel's runfiles working directory for the verifier's declared paths.
set -eu
exec "$@"
