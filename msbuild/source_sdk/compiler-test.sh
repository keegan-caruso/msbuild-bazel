#!/usr/bin/env bash
# Exercise the assembled SDK without compiling a test runner against it.
set -euo pipefail
host=$1
roslyn=${host%/*}/sdk/$2/Roslyn/bincore
export DOTNET_CLI_HOME="$TEST_TMPDIR" DOTNET_CLI_TELEMETRY_OPTOUT=1
if command -v sha256sum >/dev/null; then
    sha256sum "$roslyn/Microsoft.CodeAnalysis.CSharp.dll"
else
    shasum -a 256 "$roslyn/Microsoft.CodeAnalysis.CSharp.dll"
fi
"$host" exec "$roslyn/csc.dll" -version
# A missing semicolon exercises C# parsing with no restore or reference packs.
echo 'class Probe { int x }' > "$TEST_TMPDIR/Probe.cs"
if "$host" exec "$roslyn/csc.dll" -nologo -nostdlib -target:library "$TEST_TMPDIR/Probe.cs" > "$TEST_TMPDIR/result"; then
    echo 'Compiler accepted invalid C#' >&2
    exit 1
fi
grep -F CS1002 "$TEST_TMPDIR/result"
