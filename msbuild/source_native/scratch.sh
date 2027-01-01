#!/bin/bash
# PCHs, F# Source Link and LLD version definitions embed absolute paths.
# Only concurrent actions needing the very same stable path must wait.
claim_scratch() {
    [[ $1 =~ ^[a-z0-9-]+$ ]] || return 1
    local path=${TMPDIR:-/tmp}/rules-msbuild-$1 owner misses=0
    until mkdir -m 700 "$path" 2>/dev/null; do
        if [[ -d $path && ! -L $path && -O $path && -f $path/owner ]] &&
           read -r owner < "$path/owner" && [[ $owner =~ ^[0-9]+$ ]] && kill -0 "$owner" 2>/dev/null; then
            misses=0
            sleep 1
        elif (( ++misses >= 3 )); then
            # Allow for a racing claim or cleanup, but never take over stale state.
            echo "Cannot claim native scratch directory: $path" >&2
            return 1
        else
            sleep 0.1
        fi
    done
    echo "$$" > "$path/owner" || return 1
    printf '%s\n' "$path"
}

# Release the stable name atomically before removing a large source tree.
release_scratch() {
    local retired
    retired=$(mktemp -d "$1.cleanup.XXXXXXXX")
    mv "$1" "$retired/"
    rm -rf "$retired"
}
