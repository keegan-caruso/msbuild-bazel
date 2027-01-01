#!/usr/bin/env bash
set -euo pipefail
export LC_ALL=C

build_id() {
    readelf -n "$1" | awk '/Build ID:/ {print $3}'
}

check_elf() {
    local original=$1 binary=$2 symbols=$3
    grep -aqF .debug_info "$original"
    grep -aqF .debug_info "$symbols"
    if grep -aqF .debug_info "$binary"; then exit 1; fi
    test "$(stat -Lc %s "$binary")" -lt "$(stat -Lc %s "$original")"
    test ! -e "$binary.dbg"
}

check_symbols() {
    local original=$1 binary=$2 symbols=$3 symbol=$4 source=$5 id address
    check_elf "$original" "$binary" "$symbols"
    wc -c "$original" "$binary" "$symbols"
    id=$(build_id "$original")
    test -n "$id"
    test "$id" = "$(build_id "$binary")"
    test "$id" = "$(build_id "$symbols")"
    address=$(nm -n "$binary" | awk -v symbol="$symbol" '$3 == symbol { print $1 }')
    test -n "$address"
    addr2line -e "$symbols" "$address" | grep -F "$source:"
    if command -v lldb >/dev/null; then
        lldb --no-lldbinit --batch "$binary" -o "target symbols add \"$symbols\"" \
            -o "image lookup -vn $symbol" | grep -F "$source:"
    fi
}

# Optional real runtime probe. Pass the original, stripped and .dbg files.
if [[ $1 == --system-native ]]; then
    command -v lldb
    check_symbols "$2" "$3" "$4" SystemNative_GetPid pal_process.c
    python3 -I - "$3" <<'PY'
import ctypes, os, sys
library = ctypes.CDLL(os.path.abspath(sys.argv[1]))
assert library.SystemNative_GetPid() == os.getpid()
PY
    exit
fi

debug=$1
reference=$2
shift
while (( $# )); do
    output=$1
    symbols=$2
    shift 2
    test ! -e "$output/unrelated"
    test ! -e "$symbols/unrelated.dbg"
    check_symbols "$debug/dotnet" "$output/dotnet" "$symbols/dotnet.dbg" main strip_debug.c
    "$output/dotnet"
    cmp "$reference/dotnet" "$output/dotnet"
    for name in shared/runtime.so "shared/native helper"; do
        check_elf "$debug/$name" "$output/$name" "$symbols/$name.dbg"
        cmp "$reference/$name" "$output/$name"
    done
    # Only the source directory changed. The execution bytes must stay identical.
    grep -aqF /fixture/source "$symbols/shared/runtime.so.dbg"
    grep -aqF /fixture/edited "$symbols/shared/native helper.dbg"
    cmp "$output/shared/runtime.so" "$output/shared/native helper"
    for name in shared/managed.dll shared/managed.pdb "shared/not elf.so"; do
        cmp "$debug/$name" "$output/$name"
        test ! -e "$symbols/$name.dbg"
    done
    for name in dotnet shared/runtime.so "shared/native helper" shared/managed.dll shared/managed.pdb "shared/not elf.so"; do
        test "$(stat -Lc %a "$output/$name")" = "$(stat -Lc %a "$debug/$name")"
    done
done
