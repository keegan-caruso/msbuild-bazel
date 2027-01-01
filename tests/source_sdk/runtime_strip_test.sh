#!/usr/bin/env bash
set -euo pipefail
debug="$1"
for output in "$2" "$3"; do
    test ! -e "$output/unrelated"
    for name in dotnet shared/runtime.so "shared/native helper"; do
        grep -aqF .debug_info "$debug/$name"
        if grep -aqF .debug_info "$output/$name"; then exit 1; fi
        test "$(stat -Lc %s "$output/$name")" -lt "$(stat -Lc %s "$debug/$name")"
        cmp "$2/$name" "$output/$name"
    done
    test -x "$output/dotnet"
    for name in shared/managed.dll shared/managed.pdb "shared/not elf.so"; do
        cmp "$debug/$name" "$output/$name"
    done
    for name in dotnet shared/runtime.so "shared/native helper" shared/managed.dll shared/managed.pdb "shared/not elf.so"; do
        test "$(stat -Lc %a "$output/$name")" = "$(stat -Lc %a "$debug/$name")"
    done
done
