#!/usr/bin/env bash
# Appended to each owned launcher's quoted configuration.
args=()
added=0
ended=0
for argument in "$@"; do
    if [[ "$argument" == -- && "$ended" == 0 ]]; then
        if [[ "$read_only" == 1 && "$added" == 1 ]]; then args+=(--remote_upload_local_results=false); fi
        ended=1
    fi
    if [[ "$ended" == 0 && "$read_only" == 1 && "$argument" == --remote_upload_local_results* && "$argument" != --remote_upload_local_results=false ]]; then
        echo 'Cannot override the saved read-only Bazel cache policy' >&2; exit 2
    fi
    args+=("$argument")
    if [[ "$ended" == 1 ]]; then continue; fi
    case "$argument" in
        build|run|test|cquery|aquery|query|fetch)
            if [[ "$added" == 0 ]]; then
                if (( ${#options[@]} )); then args+=("${options[@]}"); fi
                added=1
            fi ;;
    esac
done
if [[ "$read_only" == 1 && "$added" == 1 && "$ended" == 0 ]]; then args+=(--remote_upload_local_results=false); fi
exec "$bazelisk" "${args[@]}"
