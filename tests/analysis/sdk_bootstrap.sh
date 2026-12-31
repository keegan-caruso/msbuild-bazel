#!/usr/bin/env bash
# Exercise the SDK-only bootstrap and the managed runtime copy protocol.
set -euo pipefail
runner="$PWD/$1/ArtifactTools.dll"
dotnet="$PWD/$2"
test -f "$runner"
test ! -e "$1/.bootstrap"
fixture_runtime() { "$dotnet" "$runner" runtime "$1"; }
folder="$(mktemp -d "$TEST_TMPDIR/sdk-bootstrap.XXXXXX")"
trap 'rm -rf "$folder"' EXIT
for newline in lf crlf; do
    work="$folder/$newline"
    mkdir -p "$work/SDK with spaces/sdk/11.0.101/space directory"
    (
        cd "$work"
        files=('SDK with spaces/dotnet.exe' 'SDK with spaces/sdk/11.0.101/space directory/reference file.dll')
        for file in "${files[@]}"; do printf '%s' "$file" > "$file"; done
        ending='\n'
        test "$newline" != crlf || ending='\r\n'
        printf "%s$ending" 'SDK with spaces' host.runtime "${files[@]}" > 'copy response file.params'
        fixture_runtime 'copy response file.params'
        printf "%s$ending" . root.runtime "./${files[0]}" > root.params
        fixture_runtime root.params
        cmp "${files[0]}" "root.runtime/${files[0]}"
        for file in "${files[@]}"; do cmp "$file" "host.runtime/${file#SDK with spaces/}"; done
    )
done
