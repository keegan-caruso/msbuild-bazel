#!/usr/bin/env bash
# Follow the local SDK driver's scratch logs while Bazel buffers action output.
set -euo pipefail

launcher=${RULES_MSBUILD_BAZEL:-${RULES_MSBUILD_BAZELISK:-bazel}}
startup=()
for arg in "$@"; do
    case "$arg" in
        build|run|test) break ;;
        -*) startup+=("$arg") ;;
        *) break ;;
    esac
done
case "${arg:-}" in
    build|run|test) ;;
    *) echo "Usage: bash progress.sh [startup options] build|run|test TARGET [options]" >&2; exit 2 ;;
esac
root=$("$launcher" ${startup[@]+"${startup[@]}"} info execution_root)
# The worker mirrors milestones into Bazel's per-action execroot until the action exits.
sandbox=${root%/execroot/*}/sandbox
stamp=$(mktemp)

follow() {
    shopt -s nullglob
    local log phase line index
    local -a seen=() counts=()
    while true; do
        for log in {"$root","$sandbox"/*/*/execroot/"${root##*/}"}/bazel-out/*/bin/external/*/product.{generated,stages/*}/repositories.log; do
            [[ $log -nt $stamp ]] || continue
            phase=${log%/repositories.log}
            phase=${phase#*/bin/external/}
            index=0
            while [[ -n ${seen[index]:-} && ${seen[index]} != "$log" ]]; do
                ((index+=1))
            done
            seen[index]=$log
            local n=0
            # The driver removes its scratch directory as each action finishes.
            while IFS= read -r line; do
                ((n+=1))
                if (( n > ${counts[index]:-0} )); then
                    printf '[SDK %s] %s\n' "$phase" "$line" >&2
                    counts[index]=$n
                fi
            done < "$log" || :
        done
        sleep 1
    done
}

follow &
watcher=$!
trap 'kill "$watcher" 2>/dev/null || :; wait "$watcher" 2>/dev/null || :; rm -f "$stamp"' EXIT
"$launcher" "$@"
