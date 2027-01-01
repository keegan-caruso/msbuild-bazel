#!/bin/bash
set -euo pipefail
sdk=$1
candidate=$2
component=$3
report=$4
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

# The muxer uses its physical path. Avoid escaping into the output base via
# Bazel's sandbox links, and give it only the staged runtime and no SDK.
cp -RL "$candidate" "$tmp/runtime"
runtime=$tmp/runtime
test ! -e "$runtime/sdk"
test ! -e "$runtime/packs"
shared=shared/Microsoft.NETCore.App/@RUNTIME_VERSION@
products=(dotnet host/fxr/@RUNTIME_VERSION@/libhostfxr.so "$shared"/{libhostpolicy.so,libclrjit.so,libcoreclr.so})
for path in "${products[@]}"; do
    case "$path" in
        */libclrjit.so) group=jit ;;
        */libcoreclr.so) group=coreclr ;;
        *) group=host ;;
    esac
    test -f "$sdk/$path"
    test -f "$runtime/$path"
    if cmp -s "$sdk/$path" "$runtime/$path"; then
        if [[ $group == "$component" ]]; then echo "Unchanged $path" >&2; exit 1; fi
    elif [[ $group != "$component" ]]; then
        echo "Unexpected change to $path" >&2
        exit 1
    fi
done
(cd "$runtime" && sha256sum "${products[@]}") > "$report"
if ! env -i PATH=/usr/bin:/bin LANG=C.UTF-8 HOME="$tmp" DOTNET_ROOT="$runtime" \
        DOTNET_HOST_TRACE=1 DOTNET_ReadyToRun=0 LD_DEBUG=libs \
        "$runtime/dotnet" "$sdk/sdk/@SDK_VERSION@/Roslyn/bincore/csc.dll" -version \
        >> "$report" 2>"$tmp/trace"; then
    tail -100 "$tmp/trace" >&2
    exit 1
fi
for path in "${products[@]:1}"; do
    if ! grep -Fq "calling init: $runtime/$path" "$tmp/trace"; then
        echo "Loader did not initialize $path from the candidate runtime" >&2
        exit 1
    fi
done
if [[ $component == host ]]; then grep -Fq 'RBE04 tracing enabled' "$tmp/trace"; fi
