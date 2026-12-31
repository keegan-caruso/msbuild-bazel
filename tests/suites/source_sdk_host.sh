#!/usr/bin/env bash
set -euo pipefail
sdk_dir="$PWD/msbuild/source_sdk"
assert_contains() { grep -Fq -- "$2" "$1" || { cat "$1" >&2; echo "Missing: $2" >&2; exit 1; }; }
# Check early host rejection without fetching inputs or starting a producer.
(
    uname() { echo unsupported; }
    if (source "$sdk_dir/preflight.sh") > "$TEST_TMPDIR/preflight.log" 2>&1; then
        echo "Unsupported source SDK host accepted" >&2
        exit 1
    fi
    assert_contains "$TEST_TMPDIR/preflight.log" "Use native Debian 13 ARM64."
)

# Simulate the supported host and verify that startup options precede info.
(
    uname() { if [[ $1 == -s ]]; then echo Linux; else echo aarch64; fi; }
    source() { ID=debian VERSION_ID=13; }
    curl() { :; }
    git() { :; }
    python3() { :; }
    gpg() { :; }
    gpgv() { :; }
    clang-22() { :; }
    lld-22() { :; }
    fixture_manifest="$PWD/containers/debian-trixie.lock.json"
    sha256sum() {
        [[ $1 == /etc/rules-msbuild-toolchain.json ]] || return 1
        if type -P sha256sum >/dev/null; then
            command sha256sum "$fixture_manifest"
        else
            shasum -a 256 "$fixture_manifest"
        fi
    }
    df() { [[ "$3" == "/work/base" ]] && echo 80G; }
    launcher() {
        [[ "$*" == '--batch --output_base=/work/base info output_base' ]] || return 1
        echo /work/base
    }
    RULES_MSBUILD_BAZEL=launcher
    RULES_MSBUILD_BAZELISK=missing
    . "$sdk_dir/preflight.sh" --batch --output_base=/work/base
    # The standalone compiler uses the native layer, which has no VMR tools.
    (
        command() {
            if [[ $1 == -v && $2 =~ ^(gpg|gpgv|curl|git)$ ]]; then return 1; fi
            builtin command "$@"
        }
        sed -e 's/^selection="source"/selection="downloaded-standalone"/' \
            -e "s|^toolchain_sha256=.*|toolchain_sha256=$toolchain_sha256|" "$sdk_dir/preflight.sh" > "$TEST_TMPDIR/check.sh"
        . "$TEST_TMPDIR/check.sh" --batch --output_base=/work/base
    )
    unset RULES_MSBUILD_BAZEL
    RULES_MSBUILD_BAZELISK=launcher
    . "$sdk_dir/preflight.sh" --batch --output_base=/work/base
    { cat "$fixture_manifest"; printf '\n'; } > "$TEST_TMPDIR/tampered.json"
    fixture_manifest="$TEST_TMPDIR/tampered.json"
    if (. "$sdk_dir/preflight.sh") > "$TEST_TMPDIR/tampered.log" 2>&1; then
        echo "Tampered toolchain manifest accepted" >&2
        exit 1
    fi
    assert_contains "$TEST_TMPDIR/tampered.log" "Toolchain manifest does not match"
)

(
    cd "$TEST_TMPDIR"
    # Preserve the first diagnostic even when it falls outside the log tail.
    if (
        source "$sdk_dir/build-native.sh"
        log_build bash -c 'echo "[10:00:00.00] Building roslyn"; echo "App.csproj: error NU1101: missing"; printf "%s\n" {1..150}; exit 7'
    ) > failure.log 2>&1; then
        echo "VMR failure lost in log pipeline" >&2
        exit 1
    fi
    assert_contains failure.log "Building roslyn"
    assert_contains failure.log "App.csproj: error NU1101: missing"
)

(
    cd "$TEST_TMPDIR"
    source "$sdk_dir/build-native.sh"
    # Verify the properties on the VMR command and in fresh child processes.
    log_build() {
        printf '%s\n' "$@" > args
        assert_contains args /p:Deterministic=true
        assert_contains args /p:DeterministicTimestamp=1980-01-01T00:00:00Z
        bash -c '[[ $Deterministic == true && $DeterministicTimestamp == 1980-01-01T00:00:00Z ]]'
        [[ $1 == ./build.sh ]]
        printf '  [10:01] Building runtime\n  [10:02] Building runtime...done\n  [10:03] Building roslyn...done\n' > repositories.log
    }
    build_vmr 2> progress
    assert_contains progress "VMR elapsed "
    assert_contains progress "[10:02] Building runtime...done"

    # The Linux producer uses GNU tar. Vary the order, clock and file mode.
    if tar --version | grep -q 'GNU tar'; then
        umask 077
        write_report
        [[ $(tar -tf result.tar) == repositories.txt ]]
        [[ $(TZ=UTC LC_ALL=C tar -tvf result.tar) == *"1970-01-01 00:00 repositories.txt" ]]
        printf 'roslyn\nruntime\n' > expected
        tar -xOf result.tar repositories.txt | cmp - expected
        mv result.tar first.tar
        printf '[12:00] Building roslyn...done\n[12:01] Building runtime...done\n' > repositories.log
        chmod 644 repositories.txt
        write_report
        cmp first.tar result.tar

        # Arcade should register the same archive hash for either staging tree.
        printf '%s\n' '--numeric-owner --owner=2001 --group=2001' 'tar -cf - . | pigz &gt; archive' > archives.targets
        pin_runtime_archive_times archives.targets
        assert_contains archives.targets '| pigz -n &gt;'
        read -r -a flags < archives.targets
        mkdir first second
        touch -t 200101010000 first/{a,b} first
        touch -t 202612010000 second/{b,a} second
        for dir in first second; do
            if command -v pigz >/dev/null; then
                tar "${flags[@]}" -cf - -C "$dir" . | pigz -n > "$dir.tar.gz"
            else
                tar "${flags[@]}" -czf "$dir.tar.gz" -C "$dir" .
            fi
        done
        cmp first.tar.gz second.tar.gz
        [[ $(tar -tzf first.tar.gz) == $'./\n./a\n./b' ]]
    fi
)
