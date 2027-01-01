#!/usr/bin/env bash
# Run on disposable Debian 13 ARM64 with NativeLink 1.9.0, jq, curl,
# grpcurl 1.9.3 and Bazelisk. Only the fixture's own stores are modified.
set -euo pipefail
dir=$(cd "$(dirname "$0")" && pwd)
source "$dir/cas.sh"
cas_fixture "${1:?Expected absolute NativeLink path}" 33554432
shift
export USE_BAZEL_VERSION
USE_BAZEL_VERSION=$(cat "$dir/../../../../.bazelversion")
cd "$root"
touch MODULE.bazel
head -c 110000 /dev/urandom > seed
digest=$(sha256sum seed | cut -d' ' -f1)
cat > BUILD.bazel <<'BUILD'
genrule(
    name = "probe",
    srcs = ["seed"],
    outs = ["result"],
    cmd = "echo $$PHASE > $@; sha256sum < $(location seed) >> $@; chmod u+w $(location seed); echo mutated > $(location seed)",
    exec_properties = {
        "OSFamily": "linux",
        "cpu_count": "1",
        "rules-msbuild-worker": "smoke",
    },
)
BUILD

# Every invocation has a different action key, worker process, work directory
# and private filesystem CAS. The seed and its digest are constant.
probe() {
    local phase=$1 rc=0
    shift
    jq --arg root "$root/$phase" --arg central "$central" --arg scheduler "$scheduler" '
        .stores[0].grpc.endpoints[0].address = ("grpc://" + $central) |
        .stores[1].fast_slow.fast.filesystem |= (
            .content_path = ($root + "/cas") | .temp_path = ($root + "/tmp")
        ) |
        .workers[0].local |= (
            .work_directory = ($root + "/work") |
            .single_use = true |
            .worker_api_endpoint.uri = ("grpc://" + $scheduler)
        )
    ' "$dir/../smoke.json" | jq --arg endpoint "grpc://$host" -f "$dir/../worker-cas.jq" > "$phase.json"
    timeout -k 5s 90s "$binary" "$phase.json" > "$phase-worker.log" 2>&1 &
    cas_worker=$!
    timeout -k 5s 75s "${RULES_MSBUILD_BAZELISK:-bazelisk}" --ignore_all_rc_files --batch \
        --output_base="$root/build" build //:probe "$@" --jobs=1 --action_env=PHASE="$phase" \
        --remote_cache="grpc://$central" --remote_executor="grpc://$central" --disk_cache= \
        --remote_retries=0 --spawn_strategy=remote --noremote_accept_cached \
        --noremote_local_fallback --noremote_upload_local_results \
        --execution_log_json_file="$root/$phase-actions.json" >"$phase.log" 2>&1 || rc=$?
    if [[ $phase == corrupt ]]; then
        echo "Checking rejection before command execution"
        [[ $rc == 34 && ! -e bazel-bin/result ]]
        grep -Eq "Error during prepare_action.*Hash verification using SHA256 failed: client declared SHA256:$digest," "$phase-worker.log"
        if grep -q 'Executing command' "$phase-worker.log"; then exit 1; fi
        wait "$cas_worker"
        unset cas_worker
        return
    fi
    if (( rc != 0 )); then
        tail -30 "$phase.log" "$phase-worker.log" >&2
        exit 1
    fi
    wait "$cas_worker"
    unset cas_worker
    jq -es 'any(.[]; .mnemonic == "Genrule" and .runner == "remote" and (.cacheHit | not))' \
        "$phase-actions.json" >/dev/null
    printf '%s\n%s  -\n' "$phase" "$digest" > expected
    cmp expected bazel-bin/result
    cas_read "$central" expected > direct
    cmp expected direct
    echo "$phase worker read the expected bytes and published its result centrally"
}

probe cold "$@"
host_file=$(cas_blob host seed)
central_file=$(cas_blob central seed)
cmp seed "$host_file"
cmp seed "$central_file"
mode=$(stat -c %a "$host_file")

# A fresh worker must read the good local copy despite a bad central copy.
chmod u+w "$central_file"
head -c 110000 /dev/urandom > "$central_file"
probe warm "$@"
cmp seed "$host_file"
[[ $(stat -c %a "$host_file") == "$mode" ]]

# Reverse the fault. The host copy has the right length but the wrong hash.
cat seed > "$central_file"
chmod u+w "$host_file"
head -c 110000 /dev/urandom > "$host_file"
rm -f bazel-bin/result
probe corrupt "$@"
echo "Verified worker input isolation and digest rejection."
