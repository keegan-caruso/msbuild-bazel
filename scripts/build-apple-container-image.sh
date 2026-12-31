#!/usr/bin/env bash
# Load a Bazel-built OCI archive and pin the imported digest for the guest.
set -euo pipefail
repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"
arch="${RULES_MSBUILD_CONTAINER_ARCH:-arm64}"
case "$arch" in arm64|amd64) ;; *) echo 'RULES_MSBUILD_CONTAINER_ARCH must be arm64 or amd64.' >&2; exit 2 ;; esac
command -v container >/dev/null || { echo 'Install Apple container first.' >&2; exit 1; }
bazelisk="${RULES_MSBUILD_BAZELISK:-bazelisk}"
variant="${RULES_MSBUILD_CONTAINER_VARIANT:-full}"
case "$variant" in
    full) variant= ;;
    managed|native) ;;
    *) echo 'RULES_MSBUILD_CONTAINER_VARIANT must be full, managed or native.' >&2; exit 2 ;;
esac
image_dir="$repo_root/.cache/apple-container/$arch${variant:+/$variant}"
mkdir -p "$image_dir"
target="//containers:apple_container_${variant:+${variant}_}dev_tar"
"$bazelisk" "$@" build "$target" "--platforms=//containers:linux_$arch" --jobs=2 2>&1 | tee "$image_dir/build.log"
archive=$("$bazelisk" "$@" cquery "$target" "--platforms=//containers:linux_$arch" --output=files)
[[ -f "$archive" ]] || { echo "Expected a single OCI archive from $target" >&2; exit 1; }
container image load --input "$archive"
built="rules_msbuild-debian13-${variant:+$variant-}dev:$arch"
tag="${RULES_MSBUILD_CONTAINER_TAG:-$built}"
if [[ "$tag" != "$built" ]]; then container image tag "$built" "$tag"; fi
container image inspect "$tag" > "$image_dir/image.json"
reference=$(python3 - "$image_dir/image.json" <<'PY'
import json, re, sys
from pathlib import Path
config = json.loads(Path(sys.argv[1]).read_text())[0]['configuration']
digest = config['descriptor']['digest']
if not re.fullmatch(r'sha256:[0-9a-f]{64}', digest):
    raise SystemExit('Expected an immutable OCI image digest')
print(config['name'].rsplit(':', 1)[0] + '@' + digest)
PY
)
container image tag "$tag" "$reference"
printf '%s\n' "$reference" > "$image_dir/image.ref"
echo "Pinned image: $reference"
