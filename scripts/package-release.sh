#!/usr/bin/env bash
# Package only committed sources. A GitHub squash merge changes the archive
# commit, so always package the intended tag commit before publishing.
set -euo pipefail
if [[ $# != 1 || -z "$1" || -e "$1" || -L "$1" ]]; then
    echo 'Usage: bash scripts/package-release.sh NEW_DIRECTORY' >&2
    exit 2
fi
mkdir -p "$1"
out=$(cd "$1" && pwd)
cd "$(dirname -- "${BASH_SOURCE[0]}")/.."
commit=$(git rev-parse HEAD)
version=$(git show "$commit:MODULE.bazel" | sed -n 's/^    version = "\([0-9.]*\)",$/\1/p')
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
name=rules_msbuild-$version
archive=$name.tar.gz
registry="$out/registry/modules/rules_msbuild"
mkdir -p "$registry/$version"
git archive --prefix="$name/" --format=tar.gz -o "$out/$archive" "$commit"
git show "$commit:.bcr/metadata.json" > "$registry/metadata.json"
git show "$commit:MODULE.bazel" > "$registry/$version/MODULE.bazel"
git show "$commit:.bcr/presubmit.yml" > "$registry/$version/presubmit.yml"
integrity=sha256-$(openssl dgst -sha256 -binary "$out/$archive" | openssl base64 -A)
cat > "$registry/$version/source.json" <<JSON
{
    "integrity": "$integrity",
    "strip_prefix": "$name",
    "url": "https://github.com/keegan-caruso/msbuild-bazel/releases/download/v$version/$archive"
}
JSON
(cd "$out/registry" && COPYFILE_DISABLE=1 tar -czf "$out/$name-bcr.tar.gz" modules)
(
    cd "$out"
    for file in "$archive" "$name-bcr.tar.gz"; do
        openssl dgst -sha256 -r "$file"
    done > SHA256SUMS
)
echo "$commit $archive $integrity"
