// rbe-helper supplies the networkless worker proxy and offline Tailscale checks.
package main

import (
	"encoding/json"
	"fmt"
	"io"
	"net"
	"net/netip"
	"os"
	"path/filepath"
	"strings"
	"time"
)

type status struct {
	BackendState, AuthURL string
	Peer                  map[string]struct{ TailscaleIPs []string }
}
type rule struct {
	IPProto []int
	Srcs    []string
	SrcCaps json.RawMessage
	Dsts    []struct {
		Net   string
		Ports struct{ First, Last int }
	}
}

func addresses(s string) (map[netip.Addr]bool, error) {
	result := map[netip.Addr]bool{}
	for _, v := range strings.Fields(s) {
		a, e := netip.ParseAddr(v)
		if e != nil {
			return nil, e
		}
		result[a] = true
	}
	if len(result) == 0 {
		return nil, fmt.Errorf("expected nonempty addresses")
	}
	return result, nil
}
func parseNetwork(value string) (netip.Prefix, error) {
	if address, err := netip.ParseAddr(value); err == nil {
		return netip.PrefixFrom(address, address.BitLen()), nil
	}
	return netip.ParsePrefix(value)
}

func addSources(sources []string, destination netip.Prefix, expected, allowed map[netip.Addr]bool) error {
	for _, source := range sources {
		prefix, err := parseNetwork(source)
		if err != nil {
			return err
		}
		if prefix.Addr().BitLen() != destination.Addr().BitLen() {
			continue
		}
		// Compare cardinality before enumerating anything; broad IPv6 prefixes
		// must fail promptly, without expanding their address space.
		hostBits := prefix.Addr().BitLen() - prefix.Bits()
		if hostBits >= 63 || uint64(1)<<hostBits > uint64(len(expected)) {
			return fmt.Errorf("broad tailnet access")
		}
		count := uint64(0)
		for address := range expected {
			if prefix.Contains(address) {
				allowed[address] = true
				count++
			}
		}
		if count != uint64(1)<<hostBits {
			return fmt.Errorf("unexpected tailnet access")
		}
	}
	return nil
}

func grants(r io.Reader, args []string, w io.Writer) error {
	if len(args) != 3 {
		return fmt.Errorf("expected client, worker and server addresses")
	}
	client, e := addresses(args[0])
	if e != nil {
		return e
	}
	worker, e := addresses(args[1])
	if e != nil {
		return e
	}
	server, e := addresses(args[2])
	if e != nil {
		return e
	}
	for a := range client {
		if worker[a] || server[a] {
			return fmt.Errorf("expected distinct client, worker and server")
		}
	}
	for a := range worker {
		if server[a] {
			return fmt.Errorf("expected distinct client, worker and server")
		}
	}
	var data struct{ PacketFilter []rule }
	if e = json.NewDecoder(r).Decode(&data); e != nil {
		return e
	}
	if data.PacketFilter == nil {
		return fmt.Errorf("missing PacketFilter")
	}
	for _, port := range []int{50051, 50061} {
		expected := map[netip.Addr]bool{}
		for a := range worker {
			expected[a] = true
		}
		if port == 50051 {
			for a := range client {
				expected[a] = true
			}
		}
		allowed := map[netip.Addr]bool{}
		for _, rule := range data.PacketFilter {
			tcp := len(rule.IPProto) == 0
			for _, p := range rule.IPProto {
				tcp = tcp || p == 6
			}
			if !tcp {
				continue
			}
			for _, dst := range rule.Dsts {
				network, e := parseNetwork(dst.Net)
				if e != nil {
					return e
				}
				matches := false
				for a := range server {
					matches = matches || network.Contains(a)
				}
				if !matches || port < dst.Ports.First || port > dst.Ports.Last {
					continue
				}
				if len(rule.SrcCaps) > 0 && string(rule.SrcCaps) != "null" && string(rule.SrcCaps) != "[]" {
					return fmt.Errorf("cannot verify capability-based access to TCP %d", port)
				}
				if err := addSources(rule.Srcs, network, expected, allowed); err != nil {
					return fmt.Errorf("TCP %d: %w", port, err)
				}
			}
		}
		if len(allowed) != len(expected) {
			return fmt.Errorf("unexpected tailnet access to TCP %d", port)
		}
		for a := range allowed {
			if !expected[a] {
				return fmt.Errorf("unexpected tailnet access to TCP %d", port)
			}
		}
		fmt.Fprintf(w, "Verified Tailscale access to TCP %d\n", port)
	}
	return nil
}
func bridge(client net.Conn, path string) {
	defer client.Close()
	upstream, e := net.DialTimeout("unix", path, 5*time.Second)
	if e != nil {
		fmt.Fprintln(os.Stderr, e)
		return
	}
	defer upstream.Close()
	done := make(chan error, 2)
	copyHalf := func(dst, src net.Conn) {
		_, err := io.Copy(dst, src)
		if c, ok := dst.(interface{ CloseWrite() error }); ok {
			if e := c.CloseWrite(); err == nil {
				err = e
			}
		}
		done <- err
	}
	go copyHalf(upstream, client)
	go copyHalf(client, upstream)
	if e := <-done; e != nil {
		client.Close()
		upstream.Close()
	}
	<-done
}
func proxy(dir string, ports []string) error {
	var listeners []net.Listener
	defer func() {
		for _, l := range listeners {
			l.Close()
		}
	}()
	for _, port := range ports {
		l, e := net.Listen("tcp4", "127.0.0.1:"+port)
		if e != nil {
			return e
		}
		listeners = append(listeners, l)
	}
	failures := make(chan error, len(ports))
	for i, l := range listeners {
		go func(l net.Listener, port string) {
			for {
				c, e := l.Accept()
				if e != nil {
					failures <- e
					return
				}
				go bridge(c, filepath.Join(dir, port))
			}
		}(l, ports[i])
	}
	return <-failures
}
func ready(ports []string) error {
	deadline := time.Now().Add(10 * time.Second)
	for {
		ok := true
		for _, port := range ports {
			c, e := net.DialTimeout("tcp4", "127.0.0.1:"+port, 100*time.Millisecond)
			if e != nil {
				ok = false
			} else {
				c.Close()
			}
		}
		if ok {
			return nil
		}
		if time.Now().After(deadline) {
			return fmt.Errorf("worker proxy readiness timed out")
		}
		time.Sleep(50 * time.Millisecond)
	}
}

func statusCommand(args []string, r io.Reader, w io.Writer) error {
	var s status
	if e := json.NewDecoder(r).Decode(&s); e != nil {
		return e
	}
	switch args[0] {
	case "state":
		if s.BackendState == "" {
			return fmt.Errorf("missing BackendState")
		}
		fmt.Fprintln(w, s.BackendState)
	case "auth-url":
		if !strings.HasPrefix(s.AuthURL, "https://login.tailscale.com/") {
			return fmt.Errorf("no sign-in URL available")
		}
		fmt.Fprintln(w, "Approve the VM in your browser:", s.AuthURL)
	case "peer":
		if len(args) != 2 {
			return fmt.Errorf("expected peer IP")
		}
		a, e := netip.ParseAddr(args[1])
		if e != nil {
			return e
		}
		for _, p := range s.Peer {
			ips := []string{}
			found := false
			for _, v := range p.TailscaleIPs {
				ip, e := netip.ParseAddr(v)
				if e != nil {
					return e
				}
				ips = append(ips, ip.String())
				found = found || ip == a
			}
			if found {
				fmt.Fprintln(w, strings.Join(ips, " "))
				return nil
			}
		}
		return fmt.Errorf("expected a visible Tailscale peer IP")
	}
	return nil
}

func run(args []string, r io.Reader, w io.Writer) error {
	if len(args) == 0 {
		return fmt.Errorf("expected proxy, ready, peer, grants, state or auth-url")
	}
	switch args[0] {
	case "proxy", "ready":
		ports := []string{"50051", "50061"}
		if args[len(args)-1] == "--host-cas" {
			ports = append(ports, "50052")
			args = args[:len(args)-1]
		}
		if args[0] == "ready" && len(args) == 1 {
			return ready(ports)
		}
		if args[0] == "proxy" && len(args) == 2 {
			return proxy(args[1], ports)
		}
		return fmt.Errorf("expected proxy <directory> or ready, optionally followed by --host-cas")
	case "grants":
		return grants(r, args[1:], w)
	case "state", "auth-url", "peer":
		return statusCommand(args, r, w)
	default:
		return fmt.Errorf("unknown command %q", args[0])
	}
}
func main() {
	if e := run(os.Args[1:], os.Stdin, os.Stdout); e != nil {
		fmt.Fprintln(os.Stderr, e)
		os.Exit(1)
	}
}
