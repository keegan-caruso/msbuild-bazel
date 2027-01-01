package main

import (
	"bytes"
	"io"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestStatus(t *testing.T) {
	for _, tc := range []struct {
		args        []string
		input, want string
		fail        bool
	}{
		{[]string{"state"}, `{"BackendState":"Running"}`, "Running\n", false},
		{[]string{"state"}, `{}`, "", true},
		{[]string{"auth-url"}, `{"AuthURL":"https://evil.invalid/"}`, "", true},
		{[]string{"peer", "fd00::1"}, `{"Peer":{"a":{"TailscaleIPs":["100.64.0.1","fd00::1"]}}}`, "100.64.0.1 fd00::1\n", false},
		{[]string{"peer", "100.64.0.2"}, `{"Peer":{}}`, "", true},
	} {
		var out bytes.Buffer
		err := run(tc.args, strings.NewReader(tc.input), &out)
		if (err != nil) != tc.fail || out.String() != tc.want {
			t.Fatalf("%v: output=%q err=%v", tc.args, out.String(), err)
		}
	}
}
func TestBridgeHalfClose(t *testing.T) {
	dir, err := os.MkdirTemp("", "rbe-proxy-")
	if err != nil {
		t.Fatal(err)
	}
	defer os.RemoveAll(dir)
	path := filepath.Join(dir, "upstream")
	up, err := net.Listen("unix", path)
	if err != nil {
		t.Fatal(err)
	}
	defer up.Close()
	tcp, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer tcp.Close()
	done := make(chan struct{})
	go func() {
		c, e := tcp.Accept()
		if e == nil {
			bridge(c, path)
		}
		close(done)
	}()
	go func() {
		c, e := up.Accept()
		if e != nil {
			return
		}
		defer c.Close()
		data, _ := io.ReadAll(c)
		c.Write(append([]byte("reply:"), data...))
	}()
	c, err := net.Dial("tcp4", tcp.Addr().String())
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	c.SetDeadline(time.Now().Add(5 * time.Second))
	c.Write([]byte("request"))
	c.(*net.TCPConn).CloseWrite()
	data, err := io.ReadAll(c)
	if err != nil || string(data) != "reply:request" {
		t.Fatalf("%q %v", data, err)
	}
	select {
	case <-done:
	case <-time.After(5 * time.Second):
		t.Fatal("bridge did not close")
	}
}

// Run the real fixed-port proxy in a child process so its listeners and goroutines
// are disposed even if a test fails. This exercises both worker endpoints.
func TestProxyProcess(t *testing.T) {
	if os.Getenv("RBE_PROXY_TEST_CHILD") != "" {
		if err := proxy(os.Getenv("RBE_PROXY_TEST_CHILD")); err != nil {
			os.Exit(2)
		}
		return
	}
	dir, err := os.MkdirTemp("", "rbe-proxy-")
	if err != nil {
		t.Fatal(err)
	}
	defer os.RemoveAll(dir)
	for _, port := range []string{"50051", "50061"} {
		l, err := net.Listen("unix", filepath.Join(dir, port))
		if err != nil {
			t.Fatal(err)
		}
		defer l.Close()
		go func(l net.Listener) {
			for {
				c, e := l.Accept()
				if e != nil {
					return
				}
				go func(c net.Conn) {
					defer c.Close()
					data, _ := io.ReadAll(c)
					c.Write(append([]byte("reply:"), data...))
				}(c)
			}
		}(l)
	}
	exe, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	cmd := exec.Command(exe, "-test.run=^TestProxyProcess$")
	cmd.Env = append(os.Environ(), "RBE_PROXY_TEST_CHILD="+dir)
	cmd.Stderr = os.Stderr
	if err := cmd.Start(); err != nil {
		t.Fatal(err)
	}
	defer func() { cmd.Process.Kill(); cmd.Wait() }()
	if err := run([]string{"ready"}, strings.NewReader(""), io.Discard); err != nil {
		t.Fatal(err)
	}
	for _, port := range []string{"50051", "50061"} {
		c, e := net.DialTimeout("tcp4", "127.0.0.1:"+port, time.Second)
		if e != nil {
			t.Fatal(e)
		}
		c.SetDeadline(time.Now().Add(5 * time.Second))
		c.Write([]byte(port))
		c.(*net.TCPConn).CloseWrite()
		data, e := io.ReadAll(c)
		c.Close()
		if e != nil || string(data) != "reply:"+port {
			t.Fatalf("port %s: %q %v", port, data, e)
		}
	}
	// Missing sockets close just that client; the listening proxy stays usable.
	if err := os.Remove(filepath.Join(dir, "50051")); err != nil {
		t.Fatal(err)
	}
	c, err := net.Dial("tcp4", "127.0.0.1:50051")
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	c.SetDeadline(time.Now().Add(5 * time.Second))
	data, err := io.ReadAll(c)
	if err != nil || len(data) != 0 {
		t.Fatalf("missing upstream: %q %v", data, err)
	}
}
