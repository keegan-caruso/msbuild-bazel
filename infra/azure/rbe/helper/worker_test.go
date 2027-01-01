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
	for _, scenario := range []string{"ready", "failed"} {
		t.Run(scenario, func(t *testing.T) {
			dir, err := os.MkdirTemp("", "rbe-worker-")
			if err != nil {
				t.Fatal(err)
			}
			defer os.RemoveAll(dir)
			for _, port := range []string{"50051", "50061"} {
				l, e := net.Listen("unix", filepath.Join(dir, port))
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
case "$1" in
proxy) echo "$$" > "$fixture/proxy.pid"; exec sleep 60 ;;
ready)
    for ((i=0;i<100;i++)); do
        if [[ -s $fixture/proxy.pid ]]; then break; fi
        sleep 0.01
    done
    [[ -s $fixture/proxy.pid ]]
    echo ready >> "$fixture/events"
    [[ $scenario == ready ]]
    ;;
esac
`)
			native := write("native", `#!/bin/bash
set -euo pipefail
kill "$(cat "$fixture/proxy.pid")"
grep -qx ready "$fixture/events"
echo native >> "$fixture/events"
`)
			environment := write("env", `docker() {
    if [[ $1 == image ]]; then
        if [[ $* == *Architecture* ]]; then echo arm64; else echo image-id; fi
        return
    fi
    [[ $1 == run && $* == *--network=none* && $* == *--cap-drop=ALL* ]] || return 1
    while [[ $# -gt 0 && $1 != -ec ]]; do shift; done
    [[ $1 == -ec ]] || return 1
    local body=$2
    body=${body//\/rbe-helper/$helper}
    body=${body//\/nativelink/$native}
    bash -ec "$body" worker "$4"
}
jq() { echo '{}'; }
sha256sum() { cat > /dev/null; }
export -f docker jq sha256sum
`)
			cmd := exec.Command("bash", script, "fixture-image", native, dir, helper)
			cmd.Env = append(os.Environ(), "BASH_ENV="+environment, "fixture="+dir, "helper="+helper, "native="+native, "scenario="+scenario)
			output, err := cmd.CombinedOutput()
			if (err == nil) != (scenario == "ready") {
				t.Fatalf("%s: %v\n%s", scenario, err, output)
			}
			events, e := os.ReadFile(filepath.Join(dir, "events"))
			if e != nil {
				t.Fatal(e)
			}
			want := "ready\n"
			if scenario == "ready" {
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
