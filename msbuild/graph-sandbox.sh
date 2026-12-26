#!/usr/bin/env bash
# Fixed paths for a single graph action.
set -euo pipefail
if [[ $OSTYPE != linux* || ! -x /usr/bin/bwrap ]]; then
    echo 'linux_stable_paths requires Linux and /usr/bin/bwrap' >&2
    exit 1
fi
sdk=$(dirname "$(realpath "$1/dotnet")"); runner=$(dirname "$(realpath "$2/GraphBuild.dll")"); output=$(realpath "$3")
contract=$(realpath "$4"); scratch=$(realpath "$5"); target=$6; mode=${7:-action}; prepared=${8:--}
# MSBuild falls back to the SDK for LocalAppData when this folder is absent.
# Create the private layout before the CLR/MSBuild can cache that choice.
mkdir -p "$scratch/.local/share"
if [[ $mode != action && $mode != prepare ]]; then echo "Invalid graph sandbox mode: $mode" >&2; exit 1; fi
base=/__rules_msbuild_graph
args=(--die-with-parent --unshare-user --unshare-pid --unshare-ipc --unshare-uts --unshare-net
      --new-session --cap-drop ALL --clearenv --proc /proc --dev /dev --tmpfs /tmp)
for path in /usr /bin /lib /lib64 /etc/ld.so.cache /etc/os-release /etc/passwd /etc/group /etc/ssl/certs /etc/nsswitch.conf; do
    if [[ -e $path ]]; then args+=(--ro-bind "$path" "$path"); fi
done
args+=(--ro-bind "$sdk" "$base/sdk" --ro-bind "$runner" "$base/runner"
       --bind "$output" "$base/output"
       --chdir "$base/output/workspace")
args+=(--ro-bind "$contract" "$base/contract.json")
contract_path="$base/contract.json"
for pair in "DOTNET_ROOT=$base/sdk" "HOME=$base/scratch" "DOTNET_CLI_HOME=$base/scratch" \
    'PATH=/usr/bin:/bin' 'TMPDIR=/tmp' 'LANG=C.UTF-8' 'TZ=UTC' \
    'DOTNET_CLI_TELEMETRY_OPTOUT=1' 'DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1' 'DOTNET_NOLOGO=1' \
    'DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false' 'DOTNET_GENERATE_ASPNET_CERTIFICATE=false' \
    'DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true' \
    'MSBUILDDISABLENODEREUSE=1' 'DOTNET_CLI_USE_MSBUILD_SERVER=false' 'MSBUILDUSESERVER=0' \
    'RULES_MSBUILD_GRAPH_TRUSTED_SDK=1'; do
    args+=(--setenv "${pair%%=*}" "${pair#*=}")
done
if [[ $prepared != - ]]; then
    # Tree-artifact leaves can be symlinks inside Bazel's outer sandbox. Resolve
    # a declared leaf before binding its real tree, as for the SDK and runner.
    prepared=$(dirname "$(dirname "$(realpath "$prepared/prepared/manifest.json")")")
    args+=(--ro-bind "$prepared" "$base/prepared"
           --setenv RULES_MSBUILD_GRAPH_PREPARED_RESTORE "$base/prepared/prepared")
    if [[ -d $prepared/prepared/.nuget ]]; then
        mkdir -p "$output/workspace/.nuget"
        packages="$prepared/prepared/.nuget"
        if [[ "${RULES_MSBUILD_PACKAGES_STAGED:-}" != 1 ]]; then
            if [[ -n "${RULES_MSBUILD_ARTIFACT_TOOLS:-}" ]]; then
                "$RULES_MSBUILD_ARTIFACT_TOOLS" stage-packages "$prepared/prepared" "$scratch/staged"
            else
                "$sdk/dotnet" exec "$runner/GraphBuild.dll" stage-packages "$prepared/prepared" "$scratch/staged"
            fi
        fi
        if [[ -d $scratch/staged/.nuget ]]; then
            # Never expose the writable staging location to the build.
            packages="$scratch/staged/.nuget"
            args+=(--ro-bind "$packages" "$base/prepared/prepared/.nuget")
            scratch="$scratch/child"
            mkdir -p "$scratch/.local/share"
        fi
        args+=(--ro-bind "$packages" "$base/output/workspace/.nuget"
               --setenv RULES_MSBUILD_GRAPH_READONLY_PACKAGES 1)
    fi
fi
args+=(--bind "$scratch" "$base/scratch")
for key in RULES_MSBUILD_GRAPH_SINGLE_NODE; do
    if value=$(printenv "$key"); then args+=(--setenv "$key" "$value"); fi
done
if [[ ${9:-0} == 1 ]]; then args+=(--setenv RULES_MSBUILD_GRAPH_PROFILE 1); fi
destination="$target"
if [[ $mode == prepare ]]; then destination="$base/output/prepared"; fi
exec /usr/bin/bwrap "${args[@]}" -- "$base/sdk/dotnet" exec "$base/runner/GraphBuild.dll" \
    "$mode" "$base/output/workspace" "$contract_path" "$base/output/report.json" "$destination"
