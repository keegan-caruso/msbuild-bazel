#!/usr/bin/env bash
set -eu
export PATH=/usr/bin:/bin
if [[ $1 == @* ]]; then
    params=()
    while IFS= read -r line; do params+=("$line"); done < "${1#@}"
    set -- "${params[@]}"
    unset params
fi
dotnet="$PWD/$1"; runner="$PWD/$2"; output="$PWD/$3"; contract="$PWD/$4"; target="$5"; mode="$8"; prepared="$9"; retain="${11}"
if test "$prepared" != -; then prepared="$PWD/$prepared"; fi
plan="${12}"
if test "$plan" != -; then plan="$PWD/$plan"; fi
shift 12
scratch=$(mktemp -d)
staging=""
trap 'rm -rf "$scratch"; if test -n "$staging"; then rm -rf "$staging"; fi' EXIT
if test "$mode" = prepare; then
    staging="$scratch/restore"
elif test "$mode" = action && test "$target" != DesignTimeBuild; then
    # Arm cleanup only after claiming our own directory on the output volume.
    mkdir -p "$output"
    mkdir "$output/.stage"
    staging="$output/.stage"
fi
build_root="${staging:-$output}"
workspace="$build_root/workspace"
mkdir -p "$workspace"
while test "$#" -gt 0; do
    source="$PWD/$1"; relative="$2"; shift 2
    test ! -e "$workspace/$relative"
    # Most adjacent sources share a parent. Avoid forking dirname and
    # mkdir for each individual file.
    case "$relative" in
        */*) parent="$workspace/${relative%/*}"; test -d "$parent" || mkdir -p "$parent" ;;
    esac
    if test "$source" = "$PWD/"; then
        : > "$workspace/$relative"
    elif test -d "$source"; then
        mkdir -p "$workspace/$relative"
        cp -pRL "$source/." "$workspace/$relative/"
    else
        cp -pL "$source" "$workspace/$relative"
    fi
done
export DOTNET_ROOT="$(dirname "$dotnet")" DOTNET_CLI_HOME="$scratch" HOME="$scratch"
if test "${RULES_MSBUILD_GRAPH_SINGLE_NODE:-}" = 1; then export TMPDIR="$scratch"; fi
export PATH="$DOTNET_ROOT:/usr/bin:/bin"
@@DOTNET_ISOLATED_ENV@@
@@WINDOWS_DOTNET_PRELUDE@@
if test "$mode" = prepare; then
    if test "${RULES_MSBUILD_PARTITION_RESTORE:-}" = create; then
        command=partition-restore
    else
        command=prepare
        output="$output/prepared"
    fi
    run_dotnet exec "$(native_path "$runner/GraphBuild.dll")" "$command" "$(native_path "$workspace")" "$(native_path "$contract")" "$(native_path "$scratch/report.json")" "$(native_path "$output")"
    exit 0
elif test "${RULES_MSBUILD_PARTITION_RESTORE:-}" = apply; then
    export RULES_MSBUILD_PARTITION_ASSETS="$(native_path "$prepared")"
elif test "$prepared" != -; then
    export RULES_MSBUILD_GRAPH_PREPARED_RESTORE="$(native_path "$prepared/prepared")"
fi
# Publish in-process after MSBuild releases the workspace.
set --
if test -n "$staging"; then set -- --publish "$(native_path "$output")" "$retain" "$(native_path "$plan")"; fi
run_dotnet exec "$(native_path "$runner/GraphBuild.dll")" action "$(native_path "$workspace")" "$(native_path "$contract")" "$(native_path "$build_root/report.json")" "$target" "$@"
