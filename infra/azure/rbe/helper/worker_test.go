package main

import (
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
)

// Exercise the unchanged container command through the real worker wrapper.
// Docker and NativeLink are replaced locally; no daemon or network is used.
func TestWorkerWrapper(t *testing.T) {
	root := os.Getenv("TEST_SRCDIR")
	if root == "" {
		t.Skip("requires Bazel runfiles")
	}
	root = filepath.Join(root, os.Getenv("TEST_WORKSPACE"))
	script := filepath.Join(root, "infra/azure/rbe/sdk-worker.sh")
	for _, scenario := range []string{"ready", "host", "failed", "corrupt", "relative-binary", "relative-helper", "relative-links", "relative-tmp", "colon"} {
		t.Run(scenario, func(t *testing.T) {
			dir := t.TempDir()
			t.Chdir(dir)
			for _, port := range []string{"50051", "50061"} {
				l, e := net.Listen("unix", port)
				if e != nil {
					t.Fatal(e)
				}
				defer l.Close()
			}
			write := func(name, content string) string {
				p := filepath.Join(dir, name)
				if e := os.WriteFile(p, []byte(content), 0755); e != nil {
					t.Fatal(e)
				}
				return p
			}
			helper := write("helper", `#!/bin/bash
set -euo pipefail
if [[ $scenario == host ]]; then
    [[ ${!#} == --host-cas ]]
else
    [[ ${!#} != --host-cas ]]
fi
case "$1" in
proxy) echo "$$" > "$fixture/proxy.pid"; exec sleep 60 ;;
ready)
    for ((i=0;i<100;i++)); do
        if [[ -s $fixture/proxy.pid ]]; then break; fi
        sleep 0.01
    done
    [[ -s $fixture/proxy.pid ]]
    echo ready >> "$fixture/events"
    [[ $scenario != failed ]]
    ;;
esac
`)
			native := write("native", `#!/bin/bash
set -euo pipefail
kill "$(cat "$fixture/proxy.pid")"
grep -qx ready "$fixture/events"
echo native >> "$fixture/events"
`)
			environment := write("env", `hash -p "$fixture_jq" jq
docker() {
    if [[ $1 == image ]]; then
        if [[ $* == *Architecture* ]]; then echo "$arch"; else echo image-id; fi
        return
    fi
    [[ $1 == run && $2 == --name && $3 == "$expected_container" ]] || return 1
    [[ $* == *--network=none* && $* == *--cap-drop=ALL* ]] || return 1
    local config arg
    for arg in "$@"; do
        if [[ $arg == *:/worker.json:ro ]]; then config=${arg%:/worker.json:ro}; fi
    done
    jq -e --arg mode "$scenario" --arg worker "$expected_worker" '
        .workers[0].local.name == $worker and
        .stores[0].grpc.endpoints[0].address == "grpc://127.0.0.1:50051" and
        .workers[0].local.worker_api_endpoint.uri == "grpc://127.0.0.1:50061" and
        (.stores[1].fast_slow.slow |
            if $mode == "host" then
                .fast_slow.fast.verify.verify_hash and
                .fast_slow.slow.grpc.endpoints[0].address == "grpc://127.0.0.1:50052"
            else
                .grpc.endpoints[0].address == "grpc://127.0.0.1:50051"
            end)
    ' "$config" || return 1
    while [[ $# -gt 0 && $1 != -ec ]]; do shift; done
    [[ $1 == -ec ]] || return 1
    local body=$2
    body=${body//\/rbe-helper/$helper}
    body=${body//\/nativelink/$native}
    bash -ec "$body" "${@:3}"
}
curl() { [[ $scenario == host && $* == *"$fixture/50052"* ]]; }
sha256sum() {
    if [[ $* == '-c -' ]]; then cat > /dev/null; return; fi
    cmp - "$native" || return 1
    case "$scenario" in
        corrupt) echo 0000000000000000000000000000000000000000000000000000000000000000 ;;
        host) echo 489a10035681c24c5a7f49021605b173687c34bcab1b87c432d8e1d91dd192b3 ;;
        *) echo 314193eb1da3ea8eb6636a4f6fdf54ea202b3522a32a7ec30b7402b867c28c72 ;;
    esac
}
hostname() { echo fixture; }
export -f hostname
export -f docker curl sha256sum
`)
			binary, links, proxy, tmp := native, dir, helper, dir
			cache, arch, worker, container := "0", "arm64", "", ""
			expectedWorker, expectedContainer := "sdk-fixture", "rules-msbuild-sdk"
			switch scenario {
			case "host":
				cache, arch, worker, container = "1", "amd64", "host-1", "slot-2"
				expectedWorker, expectedContainer = worker, container
			case "relative-binary":
				binary = "native"
			case "relative-helper":
				proxy = "helper"
			case "relative-links":
				links = "."
			case "relative-tmp":
				tmp = "."
			case "colon":
				tmp = dir + ":ro"
			}
			cmd := exec.Command("bash", script, "fixture-image", binary, links, proxy)
			cmd.Env = append(os.Environ(), "SDK_HOST_CAS="+cache, "BASH_ENV="+environment,
				"fixture_jq="+filepath.Join(root, os.Getenv("JQ_BIN")), "fixture="+dir,
				"arch="+arch, "TMPDIR="+tmp, "SDK_WORKER_NAME="+worker, "SDK_CONTAINER_NAME="+container,
				"expected_worker="+expectedWorker, "expected_container="+expectedContainer,
				"helper="+helper, "native="+native, "scenario="+scenario)
			output, err := cmd.CombinedOutput()
			if scenario != "host" && scenario != "ready" && scenario != "failed" {
				reason := "Docker bind sources must be absolute paths"
				if scenario == "corrupt" {
					reason = "Expected the NativeLink 1.9.0 Linux arm64 executable"
				}
				if err == nil || !strings.Contains(string(output), reason) {
					t.Fatalf("expected %q rejection: %v\n%s", reason, err, output)
				}
				return
			}
			if (err == nil) != (scenario != "failed") {
				t.Fatalf("%s: %v\n%s", scenario, err, output)
			}
			events, e := os.ReadFile(filepath.Join(dir, "events"))
			if e != nil {
				t.Fatal(e)
			}
			want := "ready\n"
			if scenario != "failed" {
				want += "native\n"
			}
			if string(events) != want {
				t.Fatalf("events=%q want=%q", events, want)
			}
			if strings.Contains(string(output), "python3") {
				t.Fatalf("unexpected Python execution: %s", output)
			}
		})
	}
}
