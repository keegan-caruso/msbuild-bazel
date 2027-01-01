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
	for _, scenario := range []string{"ready", "host", "failed"} {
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
        if [[ $* == *Architecture* ]]; then echo arm64; else echo image-id; fi
        return
    fi
    [[ $1 == run && $* == *--network=none* && $* == *--cap-drop=ALL* ]] || return 1
    local config arg
    for arg in "$@"; do
        if [[ $arg == *:/worker.json:ro ]]; then config=${arg%:/worker.json:ro}; fi
    done
    jq -e --arg mode "$scenario" '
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
sha256sum() { cat > /dev/null; }
export -f docker curl sha256sum
`)
			cmd := exec.Command("bash", script, "fixture-image", native, dir, helper)
			cache := "0"
			if scenario == "host" {
				cache = "1"
			}
			cmd.Env = append(os.Environ(), "SDK_HOST_CAS="+cache, "BASH_ENV="+environment,
				"fixture_jq="+filepath.Join(root, os.Getenv("JQ_BIN")), "fixture="+dir,
				"helper="+helper, "native="+native, "scenario="+scenario)
			output, err := cmd.CombinedOutput()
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
