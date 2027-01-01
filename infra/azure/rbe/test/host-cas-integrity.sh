#!/usr/bin/env bash
# Run on a disposable host with NativeLink 1.9.0, grpcurl 1.9.3, jq and curl.
# Only files inside this probe's fresh stores may be damaged.
set -euo pipefail
dir=$(cd "$(dirname "$0")" && pwd)
source "$dir/cas.sh"
# The host can hold one 768 KiB input at a time.
cas_fixture "${1:?Expected NativeLink binary}" 1048576

check_read() {
    cas_read "$host" "$root/$1" >"$root/read-$2"
    cmp "$root/$1" "$root/read-$2"
}

for name in first next short; do
    head -c 786432 /dev/urandom > "$root/$name"
    cas_write "$central" "$root/$name"
done

readers=()
for i in {1..4}; do
    check_read first "$i" &
    readers+=("$!")
done
for pid in "${readers[@]}"; do wait "$pid"; done
cmp "$root/first" "$(cas_blob host first)"
echo "Concurrent reads passed"

check_read next 5
cmp "$root/next" "$(cas_blob host next)"
[[ -z $(cas_blob host first) ]]
check_read first 6
cmp "$root/first" "$(cas_blob host first)"
[[ -z $(cas_blob host next) ]]
echo "Eviction and refetch passed"

# A short local file must be repaired from the central copy or rejected.
local_file=$(cas_blob host first)
chmod u+w "$local_file"
head -c 65536 "$root/first" > "$local_file"
if cas_read "$host" "$root/first" > "$root/repaired" 2> "$root/read.err"; then
    cmp "$root/first" "$root/repaired"
else
    grep -q "Code: DataLoss" "$root/read.err" || { cat "$root/read.err" >&2; exit 1; }
fi
cmp "$root/first" "$(cas_blob central first)"
echo "Truncated local input handled"

# Shorten a fresh central blob to force EOF during a cold fill.
upstream=$(cas_blob central short)
chmod u+w "$upstream"
head -c 131072 "$root/short" > "$upstream"
if cas_read "$host" "$root/short" > "$root/partial" 2> "$root/read.err"; then
    echo "Accepted a short upstream read" >&2
    exit 1
fi
grep -q "Code: DataLoss" "$root/read.err" || { cat "$root/read.err" >&2; exit 1; }
[[ -z $(cas_blob host short) ]]
cat "$root/short" > "$upstream"
check_read short 7
cmp "$root/short" "$(cas_blob host short)"
echo "Interrupted fill and retry passed"
