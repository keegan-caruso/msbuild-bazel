#!/usr/bin/env bash
# Fixed paths for a single graph action. Network remains available for cache IO.
set -euo pipefail
if [[ $(uname -s) != Linux || ! -x /usr/bin/bwrap ]]; then
    echo 'linux_stable_paths requires Linux and /usr/bin/bwrap' >&2
    exit 1
fi
sdk=$(dirname "$(realpath "$1/dotnet")"); runner=$(dirname "$(realpath "$2/GraphBuild.dll")"); output=$(realpath "$3")
contract=$(realpath "$4"); scratch=$(realpath "$5"); target=$6; mode=${7:-action}; prepared=${8:--}
# MSBuild falls back to the SDK for LocalAppData when this folder is absent.
# Create the private layout before the CLR/MSBuild can cache that choice.
mkdir -p "$scratch/.local/share"
if [[ $mode != action && $mode != prepare && $mode != engine ]]; then echo "Invalid graph sandbox mode: $mode" >&2; exit 1; fi
base=/__rules_msbuild_graph
args=(--die-with-parent --unshare-user --unshare-pid --unshare-ipc --unshare-uts
      --new-session --cap-drop ALL --clearenv --proc /proc --dev /dev --tmpfs /tmp)
for path in /usr /bin /lib /lib64 /etc/ld.so.cache /etc/os-release /etc/passwd /etc/group /etc/ssl/certs /etc/resolv.conf /etc/hosts /etc/nsswitch.conf; do
    if [[ -e $path ]]; then args+=(--ro-bind "$path" "$path"); fi
done
args+=(--ro-bind "$sdk" "$base/sdk" --ro-bind "$runner" "$base/runner"
       --bind "$output" "$base/output"
       --bind "$scratch" "$base/scratch" --chdir "$base/output/workspace")
if [[ $mode == engine ]]; then
    args+=(--ro-bind "$(dirname "$contract")" "$base/control")
    contract_path="$base/control/$(basename "$contract")"
else
    args+=(--ro-bind "$contract" "$base/contract.json")
    contract_path="$base/contract.json"
fi
for pair in "DOTNET_ROOT=$base/sdk" "HOME=$base/scratch" "DOTNET_CLI_HOME=$base/scratch" \
    'PATH=/usr/bin:/bin' 'TMPDIR=/tmp' 'LANG=C.UTF-8' 'TZ=UTC' \
    'DOTNET_CLI_TELEMETRY_OPTOUT=1' 'DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1' 'DOTNET_NOLOGO=1' \
    'MSBUILDDISABLENODEREUSE=1' 'DOTNET_CLI_USE_MSBUILD_SERVER=false' 'MSBUILDUSESERVER=0'; do
    args+=(--setenv "${pair%%=*}" "${pair#*=}")
done
if [[ $prepared != - ]]; then
    # Tree-artifact leaves can be symlinks inside Bazel's outer sandbox. Resolve
    # a declared leaf before binding its real tree, as for the SDK and runner.
    prepared=$(dirname "$(dirname "$(realpath "$prepared/prepared/manifest.json")")")
    args+=(--ro-bind "$prepared" "$base/prepared"
           --setenv RULES_MSBUILD_GRAPH_PREPARED_RESTORE "$base/prepared/prepared")
    if [[ ${10:-0} == 1 ]]; then
        mkdir -p "$output/workspace/.nuget"
        args+=(--ro-bind "$prepared/prepared/.nuget" "$base/output/workspace/.nuget"
               --setenv RULES_MSBUILD_GRAPH_READONLY_PACKAGES 1)
    fi
fi
for key in RULES_MSBUILD_GRAPH_SINGLE_NODE RULES_MSBUILD_GRAPH_REUSE_BUILD_CACHE RULES_MSBUILD_PROJECT_CACHE_URL RULES_MSBUILD_PROJECT_CACHE_BEARER_TOKEN RULES_MSBUILD_PROJECT_CACHE_READ_ONLY; do
    if value=$(printenv "$key"); then args+=(--setenv "$key" "$value"); fi
done
if [[ ${11:-0} == 1 ]]; then args+=(--setenv RULES_MSBUILD_GRAPH_PROFILE 1); fi
cache="$base/scratch/cache"
if [[ ${9:--} != - ]]; then
    args+=(--bind "$(realpath "$9")" "$base/cache")
    cache="$base/cache"
fi
if [[ $mode == prepare ]]; then cache="$base/output/prepared"; fi
if [[ $mode == engine ]]; then
    exec /usr/bin/bwrap "${args[@]}" -- "$base/sdk/dotnet" exec "$base/runner/GraphBuild.dll" \
        engine "$base/output/workspace" "$contract_path" "$base/output/report.json" "$cache"
fi
exec /usr/bin/bwrap "${args[@]}" -- "$base/sdk/dotnet" exec "$base/runner/GraphBuild.dll" \
    "$mode" "$base/output/workspace" "$contract_path" "$base/output/report.json" "$cache" "$target"
