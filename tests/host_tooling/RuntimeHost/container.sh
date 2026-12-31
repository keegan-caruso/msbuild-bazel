#!/bin/sh
set -eu
printf '%s\0' "$@" >> "$FIXTURE/calls"
case "$1" in
    image) echo '[{"configuration":{"name":"runtime:fixture","descriptor":{"digest":"sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}}]' ;;
    inspect) cat "$FIXTURE/$2.json" 2>/dev/null ;;
    list) echo '[]' ;;
    delete)
        grep -q 'producerArchive' "$FIXTURE/demo/setup.json" || exit 4
        test ! -f "$FIXTURE/interrupted" || exit 5
        mv "$FIXTURE/$2.json" "$FIXTURE/deleted" ;;
    cp)
        case "$2" in
            *:/demo/*) cp "$FIXTURE/seed/$(basename "$2")" "$3" ;;
            *:*/runtime-linux-arm64.tar.gz) echo package > "$3" ;;
        esac ;;
esac
