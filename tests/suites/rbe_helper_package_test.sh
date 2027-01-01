#!/usr/bin/env bash
# Verify the exact Run Command payload offline, without Azure or installation.
set -euo pipefail
script=$1
export RBE_HELPER=$2
export RG=offline VM=offline
export payload="${TEST_TMPDIR:?}/payload.sh"
az() {
    while [[ $# -gt 0 ]]; do
        if [[ $1 == --scripts ]]; then
            cp "${2#@}" "$payload"
            break
        fi
        shift
    done
    echo RBE_TAILSCALE_OK
}
export -f az
bash "$script" status
bash -n "$payload"
awk '/^base64 -d / { copying=1; next } /^RBE_HELPER_BINARY$/ { copying=0 } copying' "$payload" | base64 -d | gzip -d > "$TEST_TMPDIR/helper"
cmp "$RBE_HELPER" "$TEST_TMPDIR/helper"
checksum=$(shasum -a 256 "$RBE_HELPER" | cut -d ' ' -f 1)
grep -F "echo \"$checksum  \$helper_tmp\" | sha256sum -c -" "$payload"
[[ $(wc -c < "$payload") -lt 4000000 ]]

# Run the generated installer against a disposable directory. Its commands and
# checksum stay intact; only the installation root and host architecture change.
awk '/^# Invoked as root/ { exit } { print }' "$payload" |
    sed "s#/opt/rbe-tailscale#$TEST_TMPDIR/install#g" > "$TEST_TMPDIR/installer.sh"
uname() { echo aarch64; }
sha256sum() { shasum -a 256 "$@"; }
export -f uname sha256sum
bash "$TEST_TMPDIR/installer.sh"
cmp "$RBE_HELPER" "$TEST_TMPDIR/install/rbe-helper"
[[ -x $TEST_TMPDIR/install/rbe-helper ]]
# A checksum failure must retain the previous installed helper.
printf old-helper > "$TEST_TMPDIR/install/rbe-helper"
sed "s/$checksum/0000000000000000000000000000000000000000000000000000000000000000/" \
    "$TEST_TMPDIR/installer.sh" > "$TEST_TMPDIR/bad-installer.sh"
if bash "$TEST_TMPDIR/bad-installer.sh"; then
    echo 'Corrupt helper passed checksum verification' >&2
    exit 1
fi
[[ $(cat "$TEST_TMPDIR/install/rbe-helper") == old-helper ]]
